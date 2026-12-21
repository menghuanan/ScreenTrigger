using System.Globalization;
using System.Text.Json;

namespace ScreenTrigger.User;

internal enum PolicyMode { Inherit, Disabled, Custom }

internal sealed record ActionPolicySpec(
    PolicyMode DelayMode = PolicyMode.Inherit, int DelayMin = 20, int DelayMax = 80,
    PolicyMode CurveMode = PolicyMode.Inherit, int C1X = 12, int C1Y = -10, int C2X = -12, int C2Y = 10,
    PolicyMode OffsetMode = PolicyMode.Inherit, int XMin = -2, int XMax = 2, int YMin = -2, int YMax = 2)
{
    internal bool IsAllInherit => DelayMode == PolicyMode.Inherit && CurveMode == PolicyMode.Inherit && OffsetMode == PolicyMode.Inherit;

    internal string SummaryTag
    {
        get
        {
            var parts = new List<string>(3);
            if (DelayMode == PolicyMode.Custom) parts.Add($"延时 {DelayMin}..{DelayMax}ms");
            else if (DelayMode == PolicyMode.Disabled) parts.Add("无延时");
            if (CurveMode == PolicyMode.Custom) parts.Add("自定义曲线");
            else if (CurveMode == PolicyMode.Disabled) parts.Add("直连轨迹");
            if (OffsetMode == PolicyMode.Custom) parts.Add($"偏移 ({XMin}..{XMax},{YMin}..{YMax})");
            else if (OffsetMode == PolicyMode.Disabled) parts.Add("无偏移");
            return string.Join(" / ", parts);
        }
    }

    internal ActionPolicySpec NormalizeFor(bool supportsCurve, bool supportsOffset) => this with
    {
        CurveMode = supportsCurve ? CurveMode : PolicyMode.Inherit,
        OffsetMode = supportsOffset ? OffsetMode : PolicyMode.Inherit,
    };

    internal void Validate(bool supportsCurve, bool supportsOffset)
    {
        if (DelayMode == PolicyMode.Custom)
        {
            if (DelayMin < 0 || DelayMax > 5000) throw new FormatException("延时范围须在 0 到 5000 ms 之间。");
            if (DelayMin > DelayMax) throw new FormatException("延时的最小值不能大于最大值。");
        }
        if (supportsCurve && CurveMode == PolicyMode.Custom)
        {
            foreach (int v in (int[])[C1X, C1Y, C2X, C2Y])
                if (v < -32768 || v > 32768) throw new FormatException("曲线控制点坐标须在 -32768 到 32768 之间。");
        }
        else if (!supportsCurve && CurveMode == PolicyMode.Custom)
        {
            throw new FormatException("当前动作不支持曲线控制策略。");
        }
        if (supportsOffset && OffsetMode == PolicyMode.Custom)
        {
            foreach (int v in (int[])[XMin, XMax, YMin, YMax])
                if (v < -32768 || v > 32768) throw new FormatException("偏移范围须在 -32768 到 32768 之间。");
            if (XMin > XMax || YMin > YMax) throw new FormatException("偏移下界不能大于上界。");
        }
        else if (!supportsOffset && OffsetMode == PolicyMode.Custom)
        {
            throw new FormatException("当前动作不支持落点偏移策略。");
        }
    }

    internal Dictionary<string, object?> ToJsonObject(bool clearAllWhenInherit = false)
    {
        var obj = new Dictionary<string, object?> { ["version"] = 1 };
        if (clearAllWhenInherit && IsAllInherit)
        {
            obj["delay_ms"] = false;
            obj["curve"] = false;
            obj["offset"] = false;
            return obj;
        }
        if (DelayMode == PolicyMode.Disabled) obj["delay_ms"] = false;
        else if (DelayMode == PolicyMode.Custom) obj["delay_ms"] = new[] { DelayMin, DelayMax };

        if (CurveMode == PolicyMode.Disabled) obj["curve"] = false;
        else if (CurveMode == PolicyMode.Custom) obj["curve"] = new { c1 = new[] { C1X, C1Y }, c2 = new[] { C2X, C2Y } };

        if (OffsetMode == PolicyMode.Disabled) obj["offset"] = false;
        else if (OffsetMode == PolicyMode.Custom) obj["offset"] = new { x = new[] { XMin, XMax }, y = new[] { YMin, YMax } };
        return obj;
    }

    internal string ToLuaTable()
    {
        var parts = new List<string> { "version=1" };
        if (DelayMode == PolicyMode.Disabled) parts.Add("delay_ms=false");
        else if (DelayMode == PolicyMode.Custom) parts.Add($"delay_ms={{{DelayMin},{DelayMax}}}");

        if (CurveMode == PolicyMode.Disabled) parts.Add("curve=false");
        else if (CurveMode == PolicyMode.Custom) parts.Add($"curve={{c1={{{C1X},{C1Y}}},c2={{{C2X},{C2Y}}}}}");

        if (OffsetMode == PolicyMode.Disabled) parts.Add("offset=false");
        else if (OffsetMode == PolicyMode.Custom) parts.Add($"offset={{x={{{XMin},{XMax}}},y={{{YMin},{YMax}}}}}");
        return "{" + string.Join(",", parts) + "}";
    }
}

internal static class ActionPolicyCodec
{
    internal static bool Supports(string apiName, out bool supportsCurve, out bool supportsOffset)
    {
        supportsCurve = apiName is "click" or "click_at" or "click_anchor" or "click_target"
            or "click_target_v2" or "click_text_v2" or "move_to" or "move_to_target" or "move_to_target_v2"
            or "drag" or "drag_anchor" or "drag_targets_v2";
        supportsOffset = apiName is "click" or "click_at" or "click_anchor" or "click_target"
            or "click_target_v2" or "click_text_v2";
        return apiName is "click" or "click_at" or "click_anchor" or "click_target"
            or "click_target_v2" or "click_text_v2"
            or "move_to" or "move_to_target" or "move_to_target_v2" or "drag" or "drag_anchor"
            or "drag_targets_v2" or "mouse_down" or "mouse_up"
            or "scroll" or "scroll_anchor" or "press_key" or "key_down" or "key_up"
            or "hotkey" or "type_text" or "recorded_keys";
    }

    internal static ActionPolicySpec FromJson(JsonElement scriptDoc)
    {
        if (!scriptDoc.TryGetProperty("action_policy", out var policy) || policy.ValueKind != JsonValueKind.Object)
            return new ActionPolicySpec();
        var spec = new ActionPolicySpec();
        if (policy.TryGetProperty("delay_ms", out var delay))
        {
            if (delay.ValueKind == JsonValueKind.False) spec = spec with { DelayMode = PolicyMode.Disabled };
            else if (delay.ValueKind == JsonValueKind.Array && delay.GetArrayLength() == 2)
                spec = spec with { DelayMode = PolicyMode.Custom, DelayMin = delay[0].GetInt32(), DelayMax = delay[1].GetInt32() };
        }
        if (policy.TryGetProperty("curve", out var curve))
        {
            if (curve.ValueKind == JsonValueKind.False) spec = spec with { CurveMode = PolicyMode.Disabled };
            else if (curve.ValueKind == JsonValueKind.Object)
            {
                var c1 = curve.GetProperty("c1"); var c2 = curve.GetProperty("c2");
                spec = spec with { CurveMode = PolicyMode.Custom, C1X = c1[0].GetInt32(), C1Y = c1[1].GetInt32(), C2X = c2[0].GetInt32(), C2Y = c2[1].GetInt32() };
            }
        }
        if (policy.TryGetProperty("offset", out var offset))
        {
            if (offset.ValueKind == JsonValueKind.False) spec = spec with { OffsetMode = PolicyMode.Disabled };
            else if (offset.ValueKind == JsonValueKind.Object)
            {
                var x = offset.GetProperty("x"); var y = offset.GetProperty("y");
                spec = spec with { OffsetMode = PolicyMode.Custom, XMin = x[0].GetInt32(), XMax = x[1].GetInt32(), YMin = y[0].GetInt32(), YMax = y[1].GetInt32() };
            }
        }
        return spec;
    }

    internal static bool TryParseLuaTable(IReadOnlyList<LuaToken> tokens, int start, int limit, out int after, out ActionPolicySpec? spec)
    {
        after = start; spec = null;
        int at = start;
        if (at >= limit || tokens[at].Text != "{") return false;
        at++;
        bool sawVersion = false;
        var current = new ActionPolicySpec();

        bool TryInt(out int value)
        {
            value = 0;
            if (at >= limit) return false;
            bool neg = tokens[at].Text == "-";
            if (neg) at++;
            if (at >= limit || !int.TryParse(tokens[at].Text, NumberStyles.None, CultureInfo.InvariantCulture, out int num)) return false;
            at++;
            value = neg ? -num : num;
            return true;
        }
        bool TryPair(out int a, out int b)
        {
            a = b = 0;
            if (at >= limit || tokens[at++].Text != "{") return false;
            if (!TryInt(out a)) return false;
            if (at >= limit || tokens[at++].Text is not ("," or ";")) return false;
            if (!TryInt(out b)) return false;
            if (at < limit && tokens[at].Text is "," or ";") at++;
            return at < limit && tokens[at++].Text == "}";
        }
        bool TryAxes(string k1, string k2, out int a1, out int a2, out int b1, out int b2)
        {
            a1 = a2 = b1 = b2 = 0;
            if (at >= limit || tokens[at++].Text != "{") return false;
            bool seen1 = false, seen2 = false;
            while (at < limit && tokens[at].Text != "}")
            {
                string key = tokens[at++].Text;
                if (at >= limit || tokens[at++].Text != "=") return false;
                if (!TryPair(out int p, out int q)) return false;
                if (key == k1 && !seen1) { a1 = p; a2 = q; seen1 = true; }
                else if (key == k2 && !seen2) { b1 = p; b2 = q; seen2 = true; }
                else return false;
                if (at < limit && tokens[at].Text is "," or ";") at++;
            }
            if (at >= limit || tokens[at++].Text != "}" || !seen1 || !seen2) return false;
            return true;
        }

        while (at < limit && tokens[at].Text != "}")
        {
            string field = tokens[at++].Text;
            if (at >= limit || tokens[at++].Text != "=") return false;
            switch (field)
            {
                case "version":
                    if (sawVersion || !TryInt(out int ver) || ver != 1) return false;
                    sawVersion = true;
                    break;
                case "delay_ms":
                    if (at < limit && tokens[at].Text == "false") { at++; current = current with { DelayMode = PolicyMode.Disabled }; }
                    else if (TryPair(out int d0, out int d1)) current = current with { DelayMode = PolicyMode.Custom, DelayMin = d0, DelayMax = d1 };
                    else return false;
                    break;
                case "curve":
                    if (at < limit && tokens[at].Text == "false") { at++; current = current with { CurveMode = PolicyMode.Disabled }; }
                    else if (TryAxes("c1", "c2", out int c1x, out int c1y, out int c2x, out int c2y))
                        current = current with { CurveMode = PolicyMode.Custom, C1X = c1x, C1Y = c1y, C2X = c2x, C2Y = c2y };
                    else return false;
                    break;
                case "offset":
                    if (at < limit && tokens[at].Text == "false") { at++; current = current with { OffsetMode = PolicyMode.Disabled }; }
                    else if (TryAxes("x", "y", out int x0, out int x1, out int y0, out int y1))
                        current = current with { OffsetMode = PolicyMode.Custom, XMin = x0, XMax = x1, YMin = y0, YMax = y1 };
                    else return false;
                    break;
                default:
                    return false;
            }
            if (at < limit && tokens[at].Text is "," or ";") at++;
        }
        if (!sawVersion || at >= limit || tokens[at++].Text != "}") return false;
        after = at;
        spec = current;
        return true;
    }
}
