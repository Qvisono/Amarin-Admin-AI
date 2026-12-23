"""Сверка нормализованных запросов. Заголовки и тексты не выводятся."""
import hashlib
import json
import sys
from pathlib import Path


def size(value):
    return len(json.dumps(value, separators=(",", ":"), ensure_ascii=False).encode("utf-8"))


def compare(before, after):
    result = {}
    for case in ("agent-discovery", "chat-base-expanded", "chat-discovery", "chat-router"):
        name = case + ".json"
        data = (before / name).read_bytes()
        if data != (after / name).read_bytes():
            raise ValueError(f"Request changed in {case}")
        result[case] = {"requests": len(json.loads(data)), "sha256": hashlib.sha256(data).hexdigest()}
    return result


def estimate(path):
    off, closed, opened = json.loads(path.read_bytes())
    if not off["messages"][0] == closed["messages"][0] == opened["messages"][0]:
        raise ValueError("Agent system message changed")
    by_name = {tool["function"]["name"]: tool for tool in opened["tools"]}
    standalone = by_name["search_content"]
    fs = by_name["filesystem"]
    # Нижняя оценка альтернативы. Общие поля повторно не добавляются,
    # ограничения полей только для нового действия не кодируются.
    original = size(fs)
    params = fs["function"]["parameters"]["properties"]
    params["action"]["enum"].append("search_content")
    for name, spec in standalone["function"]["parameters"]["properties"].items():
        params.setdefault(name, spec)
    fs["function"]["description"] += " " + standalone["function"]["description"]
    return {
        "closed_tools_delta_bytes": size(closed["tools"]) - size(off["tools"]),
        "standalone_bytes_with_comma": size(standalone) + 1,
        "estimated_filesystem_delta_bytes": size(fs) - original
    }


if __name__ == "__main__":
    if len(sys.argv) != 4:
        raise SystemExit("requests.py BASE REPEAT CANDIDATE")
    base, repeat, candidate = map(Path, sys.argv[1:])
    compare(base, repeat)
    print(json.dumps({"unchanged": compare(base, candidate),
                      "schema": estimate(candidate / "agent-content-search.json")}, indent=2))
