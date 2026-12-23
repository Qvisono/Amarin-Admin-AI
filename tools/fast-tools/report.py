"""Парный анализ локальных замеров. На вход подаются каталоги отдельных запусков."""
import json
import math
import random
import statistics
import sys
from pathlib import Path


def p95(values):
    return sorted(values)[math.ceil(len(values) * 0.95) - 1]


def interval(values):
    values.sort()
    return [round(values[int(p * len(values))], 4) for p in (0.025, 0.975)]


def paired(a, b):
    # Один и тот же индекс в паре отвечает одному входу и повтору.
    rng = random.Random(20261220)
    n = len(a)
    if n < 30:
        return {}
    medians, tails = [], []
    for _ in range(2000):
        indices = rng.choices(range(n), k=n)
        x, y = [a[i] for i in indices], [b[i] for i in indices]
        medians.append(statistics.median(y) - statistics.median(x))
        tails.append(p95(y) - p95(x))
    return {"delta_p50_ci95_ms": interval(medians), "delta_p95_ci95_ms": interval(tails)}


def analyze(folder):
    logs = (folder / "logs.jsonl").exists()
    filename = "logs.jsonl" if logs else "search.jsonl"
    samples = json.loads((folder / "environment.json").read_text(encoding="utf-8"))["samples"]
    manifest = json.loads((folder / "manifest.json").read_text(encoding="utf-8"))
    rows = [json.loads(line) for line in (folder / filename).read_text(encoding="utf-8").splitlines()]
    result = {"run": folder.name, "stats": []}
    groups = {}
    for row in rows:
        if not logs and not row["correct"]:
            raise ValueError("Search mismatch")
        if logs and row["Exit"] != 0:
            raise ValueError("CLI error")
        case = row["Case"] if logs else str(manifest["size"])
        variant = row["Variant" if logs else "variant"]
        pair = row["Pair" if logs else "pair"]
        bucket = groups.setdefault((case, variant), {})
        if pair in bucket:
            raise ValueError("Duplicate observation")
        bucket[pair] = row
    if logs:
        cases = {f["Id"] for f in manifest}
        variants = {"A", "B"} if folder.name.startswith("base-") else {"A", "B", "pipe", "log"}
    else:
        cases = {str(manifest["size"])}
        variants = ({"PowerShell", "ContentSearch"} if manifest.get("shell") else
                    {"FileSearch", "ContentSearch", "preselected", "fd", "rg"})
    if set(groups) != {(c, v) for c in cases for v in variants}:
        raise ValueError("Incomplete matrix")
    if logs:
        result["missing_cases"] = {
            v: sorted(c for c in cases if any(r["Missing"] for r in groups[c, v].values()))
            for v in sorted(variants)
        }
        # Учитываем потери исходного форматтера отдельно, в том числе внутри одного примера.
        extra = result["additional_losses"] = {}
        for variant in sorted(variants - {"A"}):
            extra[variant] = {}
            for case in sorted(cases):
                lost = set()
                for pair, row in groups[case, variant].items():
                    lost.update(set(row["Missing"]) - set(groups[case, "A"][pair]["Missing"]))
                if lost:
                    extra[variant][case] = sorted(lost)
    for (case, variant), obs in groups.items():
        n = samples if not logs or case in ("ids", "events", "tail") else 1
        warmup = 3 if n > 1 or not logs else 0
        if set(obs) != set(range(-warmup, n)):
            raise ValueError(f"Incomplete run {case} {variant}")
        if n == 1:
            continue
        key = "Ms" if logs else "ms"
        times = [obs[i][key] for i in range(n)]
        stat = {"case": case, "variant": variant, "n": n,
                "p50_ms": round(statistics.median(times), 4), "p95_ms": round(p95(times), 4),
                "bytes": obs[0]["AgentBytes" if logs else "bytes"]}
        peaks = [obs[i]["SampledPeak" if logs else "PeakBytes"] or 0 for i in range(n)]
        stat["max_observed_child_bytes"] = max(peaks) or None
        if not logs:
            stat["order_differs"] = sum(not obs[i]["sameOrder"] for i in range(n))
        reference = "A" if logs else {"fd": "FileSearch", "rg": "preselected"}.get(variant)
        if not logs and manifest.get("shell") and variant == "ContentSearch":
            reference = "PowerShell"
        if reference and reference != variant:
            base = [groups[case, reference][i][key] for i in range(n)]
            stat["reference"] = reference
            stat["delta_p50_ms"] = round(statistics.median(times) - statistics.median(base), 4)
            stat["delta_p95_ms"] = round(p95(times) - p95(base), 4)
            if statistics.median(times):
                stat["speed_ratio"] = round(statistics.median(base) / statistics.median(times), 5)
            stat.update(paired(base, times))
        result["stats"].append(stat)
    return result


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("report.py RUN_DIR [RUN_DIR ...]")
    for name in sys.argv[1:]:
        path = Path(name)
        report = analyze(path)
        (path / "summary.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
        for stat in report["stats"]:
            print(stat["case"], stat["variant"], stat["n"], stat["p50_ms"], stat["p95_ms"],
                  stat.get("delta_p50_ci95_ms", "-"), stat.get("order_differs", "-"))
        if "missing_cases" in report:
            print({k: len(v) for k, v in report["missing_cases"].items()})
