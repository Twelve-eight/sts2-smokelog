#!/usr/bin/env python3
"""regression-check.py - evaluate SmokeLog's regression rows for a session.

Reads one or more JSONL session files and reports the verdict of each in-game
regression check the SmokeLog mod emits (`regression.*` checkpoint rows), plus a
process exit code: 0 = all checks that RAN passed, 1 = at least one failed,
2 = no checks ran (so a caller can tell "not exercised" from "passed").

Usage:
  python regression-check.py <session.jsonl> [more.jsonl ...]
  python regression-check.py --dir <smokelog-dir>          # newest session
"""
from __future__ import annotations

import argparse
import glob
import json
import os
import sys

CHECKS = {
    "regression.delegate.chain": "委派链：被委派的牌最终被引擎结算",
    "regression.migration.token_cap": "存档迁移：旧 30 上限已迁移到 60",
    "regression.shell.screen_opened": "外壳三选一：每层屏幕实际弹出",
}
# Event-only rows (no pass/fail of their own) that still count as evidence of exercise.
EVENT_ROWS = {"regression.delegate": "委派来源牌被打出（链路已武装）"}


def read_rows(path: str) -> list[dict]:
    rows = []
    with open(path, "r", encoding="utf-8", errors="replace") as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            try:
                rows.append(json.loads(line))
            except json.JSONDecodeError:
                continue
    return rows


def evaluate(path: str) -> tuple[int, int, list[str]]:
    rows = read_rows(path)
    passed = failed = 0
    lines: list[str] = [f"# Regression verdict - {os.path.basename(path)}", ""]

    seen: dict[str, dict] = {}
    exercised: set[str] = set()
    for r in rows:
        cid = r.get("id", "")
        if r.get("kind") == "checkpoint" and cid in CHECKS:
            seen[cid] = r
        elif cid in EVENT_ROWS:
            exercised.add(cid)

    if not seen and not exercised:
        lines.append("_no regression checks ran in this session_")
        lines.append("")
        lines.append(
            "说明：`regression.*` 行只有在对应机制**实际被触发**时才产生 —— "
            "委派链需要打出委派牌，存档迁移需要进入一次战斗，外壳需要走到首个非先古房间。"
        )
        return 0, 0, lines

    for cid, label in CHECKS.items():
        row = seen.get(cid)
        if row is None:
            # No verdict row. Say whether the mechanism was at least exercised, so a SKIP caused by
            # "never triggered" is distinguishable from one caused by a silent check.
            hint = ""
            for ev, ev_label in EVENT_ROWS.items():
                if ev in exercised and cid.startswith(ev):
                    hint = f"（{ev_label}，但无判定行）"
            lines.append(f"- **SKIP** {label} — 本次会话未触发{hint}")
            continue
        ok = bool(row.get("pass"))
        if ok:
            passed += 1
            lines.append(f"- **PASS** {label} — {row.get('note', '')}")
        else:
            failed += 1
            lines.append(
                f"- **FAIL** {label} — expected={row.get('expected')!r} actual={row.get('actual')!r}"
            )

    # Error rows are not regression failures but are worth surfacing.
    errors = [r for r in rows if r.get("kind") == "error"]
    if errors:
        lines.append("")
        lines.append(f"_{len(errors)} error row(s) in this session (see the file)_")

    lines.append("")
    lines.append(f"结果: {passed} passed, {failed} failed")
    return passed, failed, lines


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("files", nargs="*")
    ap.add_argument("--dir", default=r"G:/omp works/.tmp/smokelog")
    args = ap.parse_args()

    files = list(args.files)
    if not files:
        candidates = [
            p for p in glob.glob(os.path.join(args.dir, "*.jsonl"))
            if "archive" not in os.path.basename(p)
        ]
        if not candidates:
            print(f"no session files under {args.dir}")
            return 2
        files = [max(candidates, key=os.path.getmtime)]

    total_passed = total_failed = total_ran = 0
    for path in files:
        passed, failed, lines = evaluate(path)
        print("\n".join(lines))
        print()
        total_passed += passed
        total_failed += failed
        total_ran += passed + failed

    if total_failed:
        return 1
    if total_ran == 0:
        return 2
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
