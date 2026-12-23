"""Время полного вызова qsvlite для подсчёта строк и устойчивость индекса к замене файла."""
import json
import os
from pathlib import Path
import statistics
import subprocess
import sys
import time
import uuid

from report import p95, paired
from unpack import digest


def measure(root, samples=100):
    work = root / ("index-" + uuid.uuid4().hex)
    work.mkdir()
    print(work, flush=True)
    env = {k: str(work) for k in ("USERPROFILE", "APPDATA", "LOCALAPPDATA", "HOME", "TEMP", "TMP")}
    env.update(SystemRoot=os.environ["SystemRoot"], PATH=str(root / "bin"), NO_COLOR="1",
               QSV_NO_UPDATE="1", QSV_NO_PROGRESS="1", QSV_DISABLE_UPDATE_CHECK="1")
    exe = root / "bin/qsvlite.exe"
    if digest(exe) != json.loads((root / "hashes.json").read_bytes())[exe.name]:
        raise ValueError("Unexpected qsvlite")

    def run(command, path):
        start = time.perf_counter_ns()
        process = subprocess.run([exe, command, path], cwd=work, env=env, stdin=subprocess.DEVNULL,
                                 capture_output=True, timeout=30, check=True, creationflags=subprocess.CREATE_NO_WINDOW)
        count = int(process.stdout) if command == "count" else None
        return count, (time.perf_counter_ns() - start) / 1e6

    plain, indexed = work / "plain.csv", work / "indexed.csv"
    for file in (plain, indexed):
        file.write_bytes(b"A,B\n" + b"1,2\n3,4\n" * 500_000)
    rows = []
    idx = indexed.with_suffix(".csv.idx")
    with (work / "index.jsonl").open("x", encoding="utf-8") as file:
        for i in range(-3, samples):
            if idx.exists():
                idx.unlink()  # Только собственный временный индекс этой серии.
            row = {"pair": i}
            for path in ([plain, indexed] if i % 2 else [indexed, plain]):
                if path == indexed:
                    _, row["build"] = run("index", path)
                    row["index_bytes"] = idx.stat().st_size
                count, row[path.stem] = run("count", path)
                if count != 1_000_000 or plain.with_suffix(".csv.idx").exists():
                    raise ValueError("Unexpected row count or index")
            row["combined"] = row["build"] + row["indexed"]
            file.write(json.dumps(row) + "\n")
            if i >= 0:
                rows.append(row)

    st = indexed.stat()
    with indexed.open("r+b") as f:
        f.seek(4)
        f.write(b"1,23456\n")
    os.utime(indexed, ns=(st.st_atime_ns, st.st_mtime_ns))
    after = indexed.stat()
    if (after.st_size, after.st_mtime_ns) != (st.st_size, st.st_mtime_ns):
        raise ValueError("Fixture metadata changed")
    stale, _ = run("count", indexed)
    run("index", indexed)
    rebuilt, _ = run("count", indexed)
    if rebuilt != 999_999:
        raise ValueError("Unexpected count after rebuild")
    summary = {"samples": samples, "csv_bytes": st.st_size, "index_bytes": rows[0]["index_bytes"],
               "before_rebuild": stale, "after_rebuild": rebuilt}
    for key in ("plain", "build", "indexed", "combined"):
        values = [row[key] for row in rows]
        summary[key] = {"p50": statistics.median(values), "p95": p95(values),
                        **paired([row["plain"] for row in rows], values)}
    (work / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
    print(summary)


if __name__ == "__main__":
    measure(Path(sys.argv[1]).resolve())
