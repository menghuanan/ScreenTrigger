"""Read the committed generation, without PowerShell rounding script parameters."""
import hashlib
import json
from pathlib import Path
import re
import sys


def same(actual, expected):
    def canonical(value):
        return json.dumps(value, sort_keys=True, ensure_ascii=False)
    assert canonical(actual) == canonical(expected), (actual, expected)


def find(rows, seed):
    return next(row for row in rows if row["id"] == seed["id"])


def check_source(root, row, seed, phase):
    source = (root / row["source_path"]).read_bytes()
    assert hashlib.sha256(source).hexdigest() == row["source_sha256"]
    before, after = seed["prefix"].encode(), seed["suffix"].encode()
    assert source.startswith(before) and source.endswith(after), repr(source)
    call = source[len(before):-len(after)].decode("utf8")
    if phase == "remove":
        assert re.fullmatch(r'click_at\(\s*10,\s*20,\s*"left",\s*1\s*\)', call), call
    else:
        delay = {"add": "15,45", "change": "25,60"}[phase]
        assert "delay_ms={" + delay + "}" in call.replace(" ", ""), call
        assert re.fullmatch(r'action_with_policy\(\{[^"]+\},"click_at",10,20,"left",1\)',
                            call.replace(" ", "")), call
    # A single ASCII JSON line preserves literal CRLF across Windows stdout.
    print(json.dumps({"source": source.decode("utf8")}))


def main():
    if not __debug__:
        raise ValueError("Assertions required")
    root, cmd, *args = sys.argv[1:]
    root = Path(root)
    seed = json.loads((root.parent / "seed_summary.json").read_bytes())
    gen = json.loads((root / "catalog/current.json").read_bytes())["generation"]
    folder = root / "catalog/generations" / gen
    scripts = json.loads((folder / "script_metadata.json").read_bytes())["scripts"]
    targets = json.loads((folder / "targets.json").read_bytes())["targets"]
    if cmd == "read":
        print(json.dumps(dict(generation=gen, scripts=scripts, targets=targets)))
        return
    if cmd == "assembly":
        row = find(scripts, seed["s049"])
        assert row["revision"] == int(args[0])
        check_source(root, row, seed, args[1])
        return
    if cmd == "properties":
        rev, hotkey, delay, text = args
        prior = seed["s055"]
        row = find(scripts, prior)
        prior["action_policy"]["delay_ms"][0] = int(delay)
        next(p for p in prior["parameters"] if p["name"] == "p_edit")["default"] = text
        for key in ("parameters", "action_policy", "name", "source_sha256"):
            same(row[key], prior[key])
        assert row["revision"] == int(rev) and row["hotkey"] == hotkey, row
    elif cmd == "conditions":
        rev, threshold, low, high = args
        prior = seed["t056"]
        row = find(targets, prior)
        leaf = next(c for c in prior["conditions"]["children"] if c["id"] == "leaf_tpl")
        leaf["params"].update(threshold=float(threshold), scale_range=[float(low), float(high)])
        for key in ("conditions", "anchor_condition_id", "name", "image"):
            same(row[key], prior[key])
        assert row["revision"] == int(rev), row
    elif cmd == "backfill":
        prior = seed["t054"]
        row = find(targets, prior)
        children = row["conditions"]["children"]
        same(children[:-1], prior["conditions"]["children"])
        assert children[-1]["type"] == "color" and row["revision"] == prior["revision"] + 1
        assert row["anchor_condition_id"] == prior["anchor_condition_id"]
    else:
        raise ValueError(cmd)
    print(json.dumps(row))


if __name__ == "__main__":
    main()
