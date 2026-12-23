"""Парные сравнения первого вызова, повторного и суммы двух разных запросов."""
import json
from pathlib import Path
from statistics import median
import sys
from report import p95, paired


def analyze(folder, expected_hashes=None):
    samples = json.loads((folder / "environment.json").read_bytes())["samples"]
    manifest = json.loads((folder / "manifest.json").read_bytes())
    sizes = manifest["sizes"]
    rows = {}
    for line in (folder / "csv.jsonl").read_bytes().splitlines():
        r = json.loads(line)
        key = (r["size"], r["pair"], r["enabled"], r["call"])
        if key in rows or not r["correct"] or r["ms"] < 0:
            raise ValueError(f"Bad observation {key}")
        rows[key] = r
    if set(rows) != {(s, p, f, c) for s in sizes for p in range(-3, samples)
                     for f in (False, True) for c in range(2)}:
        raise ValueError("Incomplete matrix")
    # Старые серии до добавления профилей сохраняли только результат сверки внутри C#.
    if "useStore" in manifest:
        observed = {}
        for size in sizes:
            for call in range(2):
                hashes = {row["sha256"] for key, row in rows.items() if key[0] == size and key[3] == call}
                if len(hashes) != 1 or len(bytes.fromhex(next(iter(hashes)))) != 32:
                    raise ValueError(f"Different API content for {size}/{call}")
                observed[size, call] = hashes.pop()
        if expected_hashes is not None:
            if expected_hashes and observed != expected_hashes:
                raise ValueError("API content changed between runs")
            expected_hashes.update(observed)
    elif expected_hashes is not None:
        raise ValueError("Cannot compare multiple runs without message hashes")
    stats = []
    for size in sizes:
        for index, label in enumerate(("first", "repeat", "total")):
            calls = [index] if index < 2 else [0, 1]

            def values(field, enabled):
                return [sum(rows[size, pair, enabled, c][field] for c in calls)
                        for pair in range(samples)]

            a, b = [values("ms", flag) for flag in (False, True)]
            if values("bytes", False) != values("bytes", True):
                raise ValueError("Output mismatch")
            stats.append({"size": size, "call": label, "n": samples,
                          "p50_ms": [round(median(t), 4) for t in (a, b)],
                          "p95_ms": [round(p95(t), 4) for t in (a, b)],
                          "allocated": [median(values("allocation", f)) for f in (False, True)],
                          "speedup": round(median(a) / median(b), 3), **paired(a, b)})
    return stats


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("csv_report.py RUN [RUN ...]")
    expected = {} if len(sys.argv) > 2 else None
    for folder in map(Path, sys.argv[1:]):
        summary = analyze(folder, expected)
        (folder / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        for item in summary:
            print(folder.name, item)
