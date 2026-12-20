//! Validate explicit v2 projections without changing v1 payloads or job errors.
use serde_json::Value;

fn point(p: &Value) -> bool {
    p["x"].is_i64() && p["y"].is_i64()
}

fn score(v: &Value) -> bool {
    v.is_null() || v.as_f64().is_some_and(|n| (0.0..=1.0).contains(&n))
}

fn valid_match(m: &Value, text: bool) -> bool {
    let b = &m["bbox"];
    let c = &m["center"];
    if !point(b)
        || !point(c)
        || !m.get("confidence").is_some_and(score)
        || !matches!(
            m["space"].as_str(),
            Some("screen_physical" | "window_client_physical" | "image_pixel")
        )
    {
        return false;
    }
    for (axis, size) in [("x", "width"), ("y", "height")] {
        let Some(w) = b[size].as_i64() else {
            return false;
        };
        if w < 1 || b[axis].as_i64().unwrap().checked_add(w / 2) != c[axis].as_i64() {
            return false;
        }
    }
    if (text || m.get("polygon").is_some())
        && !(m["polygon"]
            .as_array()
            .is_some_and(|p| p.len() == 4 && p.iter().all(point))
            && m["text"].is_string()
            && m["model_id"].is_string())
    {
        return false;
    }
    m.get("evidence").is_none_or(|e| {
        e.as_array().is_some_and(|rows| {
            rows.iter().all(|leaf| {
                score(&leaf["confidence"])
                    && if leaf["skipped"] == true {
                        leaf["matched"].is_null()
                    } else {
                        leaf["matched"].is_boolean()
                    }
            })
        })
    })
}

pub(crate) fn valid_result(v: &Value) -> bool {
    let Some(items) = v["matches"].as_array() else {
        return false;
    };
    let Some(kind) = v["kind"].as_str() else {
        return false;
    };
    if v["version"] != 2
        || kind.is_empty()
        || !v["elapsed_ms"].is_u64()
        || !matches!(
            v["status"].as_str(),
            Some("completed" | "timeout" | "cancelled" | "error")
        )
        || !v["truncated"].is_boolean()
        || items.len() > 100
        || v["count"] != items.len()
        || v["found"].as_bool() != Some(!items.is_empty())
        || v.get("frame_id")
            .is_some_and(|f| f.as_str().is_none_or(str::is_empty))
    {
        return false;
    }
    if v["status"] == "error" || v["status"] == "cancelled" {
        return items.is_empty()
            && (v["status"] == "cancelled"
                || ["code", "message", "details", "retryable"]
                    .iter()
                    .all(|k| v["error"].get(*k).is_some()));
    }
    if (kind.starts_with("wait_") || v["status"] == "timeout")
        && (v["attempts"].as_u64().unwrap_or_default() == 0
            || v["condition_met"].as_bool() != Some(v["status"] == "completed"))
    {
        return false;
    }
    if matches!(
        kind,
        "wait_screen_change" | "wait_screen_stable" | "read_progress"
    ) {
        let data = &v["data"];
        let key = if kind == "read_progress" {
            "progress_percent"
        } else {
            "change_percent"
        };
        let percent_ok = match data.get(key) {
            Some(p) => p.as_f64().is_some_and(|n| (0.0..=100.0).contains(&n)),
            None => v["status"] == "timeout" && kind != "read_progress",
        };
        return items.is_empty()
            && v["frame_id"].is_string()
            && data.is_object()
            && percent_ok
            && (kind != "wait_screen_stable" || data["stable_ms"].is_u64());
    }
    if kind == "get_pixel_color" {
        return items.is_empty()
            && ["r", "g", "b"]
                .iter()
                .all(|k| v["data"]["rgb"][*k].as_u64().is_some_and(|n| n <= 255));
    }
    if kind == "capture_screen" {
        return items.is_empty() && v["data"]["image"]["image_id"].is_string();
    }
    if let Some(batch) = v.get("results") {
        let Some(rows) = batch.as_array() else {
            return false;
        };
        if !(1..=100).contains(&rows.len())
            || !v["frame_id"].is_string()
            || !rows.iter().all(|r| {
                valid_result(r) && r["frame_id"] == v["frame_id"] && r["status"] == "completed"
            })
            || v["truncated"] != rows.iter().any(|r| r["truncated"] == true)
            || !rows
                .iter()
                .flat_map(|r| r["matches"].as_array().unwrap())
                .eq(items)
        {
            return false;
        }
    }
    items
        .iter()
        .all(|m| valid_match(m, matches!(kind, "ocr" | "recognize_text" | "find_text")))
}
