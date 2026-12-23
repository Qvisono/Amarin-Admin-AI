"""Проверка парных серий диагностики, размеров каталогов и JSON."""
import json
import statistics
import sys
from pathlib import Path

from report import paired, p95


def analyze(folder):
    def read(name):
        return json.loads((folder / name).read_text(encoding="utf-8"))

    def rows(name):
        return [json.loads(line) for line in (folder / name).read_text(encoding="utf-8").splitlines()]

    manifest = read("manifest.json")
    variants = manifest["variants"]
    samples = read("environment.json")["samples"]
    groups = {(case, mode): {} for case in variants for mode in variants[case]}
    quality = "batches" in manifest
    repeat = "csvSum" in manifest
    for row in rows("observations.jsonl"):
        key = row["scenario"], row["variant"]
        obs = groups[key]
        if row["pair"] in obs or row["ms"] < 0:
            raise ValueError(f"Bad sample {key}")
        if quality:
            truncated = key == ("overflow", "net")
            if row["truncated"] != truncated or row["exact"] == truncated:
                raise ValueError(f"Unexpected event loss {key}")
        elif repeat:
            target = manifest["csvSum"] if key[0] == "csv" else len(manifest["expected"])
            if row["actual"] != target:
                raise ValueError(f"Bad repeated result {key}")
        elif row["actual"] != row["expected"] or row["actual"] != manifest[{"size": "bytes", "json": "sum"}[key[0]]]:
            raise ValueError(f"Unexpected total {key}")
        obs[row["pair"]] = row
    if not all(set(obs) == set(range(-3, samples)) for obs in groups.values()):
        raise ValueError("Incomplete pairs")
    summary = {"run": folder.name, "stats": []}
    if quality:
        facts = rows("facts.jsonl")
        ids = {row["Id"] for row in facts}
        if (len(ids) != 25 or len(facts) != 50 or not all(r["status"] for r in facts) or
                {(r["Id"], r["variant"]) for r in facts} != {(k, v) for k in ids for v in ("prefix", "diagnostic")}):
            raise ValueError("Invalid fixture matrix")
        summary["missing"] = {v: [r["Id"] for r in facts if r["variant"] == v and r["missing"]]
                              for v in ("prefix", "diagnostic")}
        if summary["missing"]["diagnostic"]:
            raise ValueError("Missing facts")
    elif repeat:
        if read("stale.json") != {"snapshot": 21, "fresh": 22}:
            raise ValueError("Missing staleness check")
    else:
        measurements = read("hyperfine.json")["results"][0]["measurements"]
        times = [r["time_wall_clock"]["value"] for r in measurements]
        if len(times) != 20 or any(r["exit_code"] or r["time_wall_clock"]["unit"] != "second"
                                   for r in measurements):
            raise ValueError("Incomplete Hyperfine measurements")
        summary["hyperfine_diskus_median_ms"] = 1000 * statistics.median(times)

    def series(case, variant, field):
        return [groups[case, variant][i][field] for i in range(samples)]

    for case, variant in groups:
        times = series(case, variant, "ms")
        stat = {"case": case, "variant": variant, "n": samples, "p50_ms": statistics.median(times),
                "p95_ms": p95(times)}
        if quality or repeat:
            stat["allocation"] = statistics.median(series(case, variant, "allocation"))
            if quality:
                stat["bytes"] = statistics.median(series(case, variant, "bytes"))
        else:
            stat["peak_child"] = max((x or 0 for x in series(case, variant, "PeakBytes"))) or None
        if variant != "net":
            stat.update(paired(series(case, "net", "ms"), times))
        summary["stats"].append(stat)
    return summary


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("phase2.py RUN_DIR [RUN_DIR ...]")
    for name in sys.argv[1:]:
        path = Path(name)
        result = analyze(path)
        (path / "summary.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
        for stat in result["stats"]:
            print(stat)
        print(result.get("missing", result.get("hyperfine_diskus_median_ms")))
