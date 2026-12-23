"""Локальная оценка пяти синтетических тел запросов. Не является usage провайдера."""
import copy
import json
import sys
from pathlib import Path

import tiktoken


def compact(value):
    return json.dumps(value, separators=(",", ":"), ensure_ascii=False)


def completed(body, tool, args, value):
    body = copy.deepcopy(body)
    if tool not in {t["function"]["name"] for t in body["tools"]}:
        raise ValueError(f"{tool} missing")
    body["messages"].extend([
        {"role": "assistant", "tool_calls": [{"id": "call-1", "type": "function",
         "function": {"name": tool, "arguments": compact(args)}}]},
        {"role": "tool", "content": value, "tool_call_id": "call-1", "name": tool}
    ])
    return body


def measure(capture, quality):
    agent, opened = json.loads((capture / "agent-discovery.json").read_bytes())[:2]
    chat = json.loads((capture / "chat-base-expanded.json").read_bytes())[0]
    task = "Read the last 100 System events. Report the last error shown and its provider."
    for body in (agent, opened):
        body["messages"][1]["content"] = task
    chat["messages"][1]["content"] = "Проверь последние 100 событий System. Назови последнюю ошибку в списке и её источник."
    enc = tiktoken.get_encoding("o200k_base")

    def count(value):
        return len(enc.encode_ordinary(value))

    rows = [json.loads(line) for line in (quality / "views.jsonl").read_text(encoding="utf-8").splitlines()]
    result = {"encoding": enc.name, "version": tiktoken.__version__, "cases": {}}
    for row in rows:
        case, mode, message = row["scenario"], row["variant"], row["message"]
        final = ("Driver, ID 1002, Нет доступа" if case != "distinct" else "Service, ID 80, Ошибка запуска")
        reply = completed(chat, "init_agent", {"prompt": task}, "Agent a1 [Completed] " + final)
        answer = completed(opened, "event_log", {"action": "read", "log_name": "System", "max_events": 100}, message)
        sizes = [count(compact(body)) for body in (chat, agent, opened, answer, reply)]
        result["cases"].setdefault(case, {})[mode] = {
            "message": count(message), "requests": sizes, "all": sum(sizes), "truncated": row["truncated"]
        }
    if len(rows) != 8 or len(result["cases"]) != 4:
        raise ValueError("Incomplete matrix")
    for pair in result["cases"].values():
        pair["saving_percent"] = round(100 * (1 - pair["compact"]["all"] / pair["net"]["all"]), 2)
    return result


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("tokens.py CAPTURE_DIR QUALITY_DIR")
    print(json.dumps(measure(Path(sys.argv[1]), Path(sys.argv[2])), indent=2))
