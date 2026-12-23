"""Функциональные пробы Windows. Только синтетика и фиксированный публичный EVTX."""
import collections
import csv
import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
import uuid
import zipfile


def ticks(text):
    date, fraction = text.rstrip("Z").split(".")
    stamp = datetime.datetime.fromisoformat(date)
    seconds = (stamp - datetime.datetime(1, 1, 1)).days * 86400 + stamp.hour * 3600 + stamp.minute * 60 + stamp.second
    return seconds * 10_000_000 + int((fraction + "0000000")[:7])


def probe(root, known_folders):
    folder = root / "bin"
    work = root / ("probe-" + uuid.uuid4().hex)
    work.mkdir()
    print(work, flush=True)
    env = {k: str(work) for k in ("USERPROFILE", "APPDATA", "LOCALAPPDATA", "HOME", "TEMP", "TMP",
                                  "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME")}
    env.update(SystemRoot=os.environ["SystemRoot"], PATH=str(folder), NO_COLOR="1", QSV_NO_UPDATE="1",
               QSV_NO_PROGRESS="1", QSV_DISABLE_UPDATE_CHECK="1", DO_NOT_TRACK="1")
    hashes = json.loads((root / "hashes.json").read_bytes())
    for name, digest in hashes.items():
        path = folder / name
        if not path.resolve().is_relative_to(folder) or hashlib.sha256(path.read_bytes()).hexdigest() != digest:
            raise ValueError(f"Bad fixture: {name}")
    report = {}

    def execute(key, name, args, data=b""):
        if name not in hashes or not name.endswith(".exe"):
            raise ValueError(name)
        start = time.perf_counter()
        proc = subprocess.run([folder / name, *args], input=data, capture_output=True, env=env,
                              cwd=work, timeout=30, creationflags=subprocess.CREATE_NO_WINDOW)
        report[key] = {"exit": proc.returncode, "ms": round((time.perf_counter() - start) * 1000, 3),
                       "stdout_bytes": len(proc.stdout), "stderr_bytes": len(proc.stderr)}
        return proc.stdout.decode("utf-8-sig"), proc.stderr.decode("utf-8", errors="replace")

    def record(key, ok, **metrics):
        expected = {"czkawka": 11, "difft": 1}.get(key, 0)
        report[key].update(verified=bool(ok and report[key]["exit"] == expected), **metrics)
        (work / "probes.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
        print(key, report[key], flush=True)

    if known_folders:
        # Только для двух программ, у которых обнаружение каталогов Windows иначе не работает.
        for key in ("USERPROFILE", "APPDATA", "LOCALAPPDATA", "HOMEDRIVE", "HOMEPATH", "USERNAME",
                    "SystemDrive", "ProgramData", "ALLUSERSPROFILE", "PUBLIC"):
            if key in os.environ:
                env[key] = os.environ[key]
        logs = [{"level": "info", "message": "drop"}, {"level": "error", "message": "Нет доступа", "id": 1001},
                {"level": "error", "message": "Нет доступа", "id": 1002}]
        data = "".join(json.dumps(line, ensure_ascii=False) + "\n" for line in logs).encode()
        out, _ = execute("hl", "hl.exe", ["--config", "-", "--paging", "never", "--color", "never",
                                         "--raw", "-l", "error"], data)
        record("hl", [json.loads(line) for line in out.splitlines()] == logs[1:])
        cfg = work / "config.json"
        cfg.write_text("{}", encoding="utf-8")
        archive = work / "text.zip"
        with zipfile.ZipFile(archive, "w") as z:
            z.writestr("abc.txt", "needle-1024\n")
        for key, option in (("rga_off", "--rga-no-cache"), ("rga_cache", "--rga-cache-path=" + str(work / "cache"))):
            out, err = execute(key, "rga.exe", [option, "--rga-config-file=" + str(cfg), "--no-config",
                                                "--fixed-strings", "--", "needle-1024", str(archive)])
            record(key, out.strip() == "abc.txt: needle-1024", no_cache_error="No cache?" in err)
        return

    # Показатели журнала. Полные записи, имена компьютеров и учётных записей в отчёт не попадают.
    fixture = str(folder / "Archive-ForwardedEvents-test.evtx")
    reference = json.loads((root / "reference.json").read_text(encoding="utf-8-sig"))
    out, _ = execute("evtx", "evtx_dump-v0.17.0.exe", ["-o", "jsonl", "-t", "1", fixture])
    events = [json.loads(row)["Event"]["System"] for row in out.splitlines() if row.strip()]
    # При наличии Qualifiers значение лежит в #text.
    ids = collections.Counter(str(value["#text"] if isinstance(value, dict) else value)
                              for value in (e["EventID"] for e in events))
    stamps = [ticks(e["TimeCreated"]["#attributes"]["SystemTime"]) for e in events]
    record("evtx", ids == reference["ids"] and len(events) == reference["count"] and
           (min(stamps), max(stamps)) == (reference["first"], reference["last"]),
           count=len(events), ids=len(ids), time_range_match=bool(stamps) and
           (min(stamps), max(stamps)) == (reference["first"], reference["last"]))
    execute("hayabusa", "hayabusa-4.5.2-win-x64.exe", ["eid-metrics", "-q", "-Q", "-K", "-U", "-f",
            fixture, "-o", "metrics.csv", "-c", str(folder / "rules/config")])
    ids = collections.Counter()
    with (work / "metrics.csv").open(encoding="utf-8-sig") as file:
        for row in csv.DictReader(file):
            ids[row["ID"]] += int(row["Total"])
    record("hayabusa", ids == reference["ids"], count=sum(ids.values()), ids=len(ids))

    duplicates = work / "duplicates"
    duplicates.mkdir()
    for name in "abc":
        (duplicates / (name + ".txt")).write_bytes((b"x" if name != "c" else b"y") * 8096)
    execute("czkawka", "windows_czkawka_cli.exe", ["dup", "-d", str(duplicates), "-H", "-Q", "-m", "1",
            "-C", str(work / "duplicates.json")])
    grouped = json.loads((work / "duplicates.json").read_bytes())
    group, = grouped["8096"]
    paths = {Path(row["path"]) for row in group}
    record("czkawka", paths == {duplicates / "a.txt", duplicates / "b.txt"} and
           len({file.read_bytes() for file in paths}) == 1 and len(list(duplicates.iterdir())) == 3)

    amounts = work / "amounts.csv"
    amounts.write_text('Name;Amount;Note\n' + '"Имя;А";"1,5";"текст ""да"""\nБ;2;\n' * 5000,
                       encoding="utf-8-sig")
    out, _ = execute("qsv_count", "qsv.exe", ["count", "-d", ";", str(amounts)])
    record("qsv_count", out.strip() == "10000")
    out, _ = execute("qsv_stats", "qsvlite.exe", ["stats", "--jsonl", "-c", "0", "-d", ";", "-s", "Amount", str(amounts)])
    stats = json.loads(out)
    record("qsv_stats", stats.get("sum") == 17500, inferred_type=stats["type"],
           cache_file=(work / "amounts.stats.csv").exists())
    out, _ = execute("nu", "nu.exe", ["--no-config-file", "--no-std-lib", "-c",
        "open --raw amounts.csv | from csv --separator ';' --no-infer | get Amount | each { str replace ',' '.' | into float } | math sum"])
    record("nu", out.strip() in ("17500", "17500.0"))


    fixture = work / "fixture"
    fixture.mkdir()
    original = fixture / "f1.py"
    original.write_text('print("needle")\n# print(1)\n', encoding="utf-8")
    calls = [
        {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-03-26",
         "capabilities": {}, "clientInfo": {"name": "synthetic", "version": "1"}}},
        {"jsonrpc": "2.0", "method": "notifications/initialized"},
        {"jsonrpc": "2.0", "method": "tools/list", "params": {}, "id": 2}]
    for i, name, query in [(3, "find_files", "f1.py"), (4, "grep", "needle")]:
        calls.append({"id": i, "jsonrpc": "2.0", "method": "tools/call",
                      "params": {"name": name, "arguments": {"query": query}}})
    out, _ = execute("fff", "fff-mcp-x86_64-pc-windows-msvc.exe",
        ["--no-update-check", "--no-watch", "--enable-home-scan=false", "--enable-root-scan=false",
         "--log-file", str(work / "probe.log"), "--history-db", str(work / "history.db"),
         "--frecency-db", str(work / "freq.db"), str(fixture)],
        "".join(json.dumps(call) + "\n" for call in calls).encode())
    answers = {obj.get("id"): obj.get("result", {}) for obj in map(json.loads, out.splitlines())}
    record("fff", "f1.py" in str(answers.get(3)) and "f1.py" in str(answers.get(4)) and
           "needle" in str(answers.get(4)))
    out, _ = execute("ast_grep", "ast-grep.exe", ["run", "--pattern", "print($A)", "--lang", "python",
                                                 "--json=compact", str(original)])
    record("ast_grep", [m["text"] for m in json.loads(out)] == ['print("needle")'])
    out, _ = execute("tokei", "tokei-x86_64-pc-windows-msvc.exe", ["--output", "json", str(fixture)])
    stats = json.loads(out)["Python"]
    record("tokei", stats["code"] == stats["comments"] == 1)
    changed = work / "changed.py"
    changed.write_text('print("changed")\n# print(1)\n', encoding="utf-8")
    out, _ = execute("difft", "difft.exe", ["--color", "never", "--exit-code", str(original), str(changed)])
    record("difft", report["difft"]["exit"] == 1 and "needle" in out and "changed" in out)
    out, _ = execute("procs", "procs.exe", ["--json", "--only", "Pid"])
    try:
        valid = bool(json.loads(out))
    except ValueError:
        valid = False
    record("procs", valid, trailing_comma=bool(re.search(r",\s*}", out)))
    for key, args in [("ef", ["--timeout-ms", "250", "amarin_test_" + uuid.uuid4().hex + ".csv"]),
                      ("goz", ["--server-version"])]:
        out, err = execute(key, key + ".exe", args)
        record(key, report[key]["exit"] == 0, daemon_mentioned=key + "d" in (out + err).lower())


if __name__ == "__main__":
    if len(sys.argv) != 2 and not (len(sys.argv) == 3 and sys.argv[2] == "--known-folders"):
        raise SystemExit("probes.py LAB [--known-folders]")
    probe(Path(sys.argv[1]).resolve(), len(sys.argv) == 3)
