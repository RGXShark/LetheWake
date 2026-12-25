"""Analyze the isolated same-table workload, without database access."""
import argparse
from bisect import bisect_left, bisect_right
import collections
import json
import math
import statistics


def pct(values, p):
    values = sorted(values)
    return round(values[math.ceil(len(values) * p / 100) - 1], 2) if values else None


def analyze(path):
    groups = collections.defaultdict(list)
    with open(path, encoding="utf-8-sig") as stream:
        for line in stream:
            item = json.loads(line)
            groups[item["kind"]].append(item)
    phases = groups["phase"]
    events = groups["event"]
    if len(phases) != 10 or not events or len(events) != len(groups["write"]):
        raise ValueError("incomplete_soak")
    puts = {}
    for put in groups["put"]:
        for i in put["ids"]:
            puts.setdefault(i, put)
    for i, sample in enumerate(events):
        if sample["i"] != i or i not in puts or sample["end"] <= sample["at"]:
            raise ValueError("missing_event_or_receipt")
    requests = sorted(groups["put"], key=lambda r: r["at"])
    starts = [p["at"] for p in requests]
    put_by_sync = {s["at"]: requests[bisect_left(starts, s["at"]):bisect_right(starts, s["end"])]
                   for s in groups["sync"]}
    report = {"verified": len(events), "durationMs": phases[-1]["end"], "rounds": []}
    for phase in phases[1:]:
        start, end = phase["at"], phase["end"]
        batch = events[phase["start"]:phase["start"] + phase["count"]]
        if len(batch) < 400:
            raise ValueError("short_sample")
        during = lambda kind: [s for s in groups[kind] if start <= s["at"] < end]
        intervals = lambda kind: [s["end"] - s["at"] for s in during(kind)]
        durations = [e["end"] - e["at"] for e in batch]
        active = [e["end"] - e["at"] for e in batch if e["at"] <= phase["scanEnd"]]
        row = dict(phase)
        row.update(p50=pct(durations, 50), p95=pct(durations, 95), p99=pct(durations, 99),
                   max=pct(durations, 100), activeP95=pct(active, 95), activeP99=pct(active, 99),
                   scanTime=round(phase["scanEnd"] - start, 1),
                   backlog=max(s["backlog"] for s in during("poll")),
                   queue99=pct([puts[e["i"]]["at"] - e["at"] for e in batch], 99),
                   writer99=pct(intervals("write"), 99), sync99=pct(intervals("sync"), 99),
                   put99=pct(intervals("put"), 99), poll99=pct(intervals("poll"), 99),
                   load99=pct([p["remote"] for p in during("put")], 99),
                   opens={o["side"]: round(o["end"] - o["at"], 1) for o in during("open")})
        # Attribute a late next dispatch to the preceding sync, its fixed wait,
        # or work before the PUT. A concurrent commit can miss an open cursor.
        matching = [(s, put_by_sync[s["at"]][0], put_by_sync[s["at"]][-1]) for s in during("sync")
                    if put_by_sync[s["at"]]]
        row.update(beforePut99=pct([p["at"]-s["at"] for s,p,_ in matching],99),
                   afterPut99=pct([s["end"]-p["end"] for s,_,p in matching],99),
                   gcPauseMs=round(during("sync")[-1]["gc"]-during("sync")[0]["gc"],1))
        tail = sorted(batch, key=lambda e: e["at"] - e["end"])[:math.ceil(len(batch) / 100)]
        total = sum(e["end"] - e["at"] for e in tail)
        waiting = sum(puts[e["i"]]["at"] - e["at"] for e in tail)
        after = sum(max(0, e["end"] - puts[e["i"]]["end"]) for e in tail)
        row["tail"] = {"n": len(tail), "queuePct": round(100 * waiting / total, 2),
                       "putPct": round(100 * (total - waiting - after) / total, 2),
                       "afterReceiptPct": round(100 * after / total, 2)}
        row["slowest"] = []
        for e in sorted(batch, key=lambda x: x["at"] - x["end"])[:5]:
            p = puts[e["i"]]
            # Visibility may precede receipt delivery. Never count that time twice.
            row["slowest"].append(dict(i=e["i"], at=round(e["at"] - start),
                latency=round(e["end"] - e["at"]), queue=round(p["at"] - e["at"]),
                putUntilVisible=round(min(e["end"], p["end"]) - p["at"]),
                afterReceipt=round(max(0, e["end"] - p["end"])), loadMs=p["remote"]))
        report["rounds"].append(row)
    report["medians"] = {}
    for mode in ("baseline", "legacy", "limited"):
        rows = [r for r in report["rounds"] if r["mode"] == mode]
        if sorted(r["round"] for r in rows) != [1, 2, 3]:
            raise ValueError("missing_round")
        report["medians"][mode] = {k: statistics.median(r[k] for r in rows) for k in
            ("p50", "p95", "p99", "queue99", "put99", "load99", "poll99", "sync99", "writer99", "beforePut99", "afterPut99", "scanTime")}
    baseline, legacy, limited = [report["medians"][m] for m in ("baseline","legacy","limited")]
    for mode in ("legacy", "limited"):
        scans = [r for r in report["rounds"] if r["mode"] == mode]
        for name in ("activeP95", "activeP99"):
            report["medians"][mode][name] = statistics.median(r[name] for r in scans)
    report["growthP95"] = round((limited["p95"] / baseline["p95"] - 1) * 100, 2)
    report["changeP99"] = round((limited["p99"] / legacy["p99"] - 1) * 100, 2)
    return report


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("raw")
    result = analyze(parser.parse_args().raw)
    print(json.dumps(result, indent=2))
    experiment = result["medians"]["limited"]
    if max(experiment["p95"], experiment["activeP95"]) > 1.1 * result["medians"]["baseline"]["p95"]:
        raise SystemExit(1)
