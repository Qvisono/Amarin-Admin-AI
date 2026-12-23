"""Проверка локальных пакетов. Установка служб и запуск команд из архивов исключены."""
import hashlib
import json
from pathlib import Path
import sys
import zipfile


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def unpack(root, rg):
    packages = json.loads(Path(__file__).with_name("packages.json").read_text(encoding="utf-8"))
    target = root / "bin"
    target.mkdir(exist_ok=False)
    hashes = {}

    def put(relative, data):
        path = target / relative
        if not path.resolve().is_relative_to(target.resolve()):
            raise ValueError(relative)
        path.parent.mkdir(parents=True, exist_ok=True)
        with path.open("xb") as file:
            file.write(data)
        hashes[relative] = hashlib.sha256(data).hexdigest()

    for item in packages:
        src = root / "packages" / item["url"].split("/")[-1]
        if digest(src) != item["sha256"]:
            raise ValueError(f"Checksum mismatch: {src.name}")
        if src.suffix == ".zip":
            with zipfile.ZipFile(src) as archive:
                for name in item["files"]:
                    entry, = [e for e in archive.namelist() if Path(e).name == name]
                    put(name, archive.read(entry))
                if src.name.startswith("hayabusa-"):
                    for entry in archive.namelist():
                        if entry.startswith(("config/", "rules/config/")) and entry.endswith((".txt", ".yaml", ".csv", ".yml")):
                            put(entry, archive.read(entry))
        else:
            put(src.name, src.read_bytes())
    if digest(rg) != "26402b94f1a2b8ebeebd3585e23cad276f93e9885b4493f4b63e2536087565c2":
        raise ValueError("Unexpected rg")
    put("rg.exe", rg.read_bytes())
    (root / "hashes.json").write_text(json.dumps(hashes, indent=2), encoding="utf-8")


if __name__ == "__main__":
    unpack(Path(sys.argv[1]), Path(sys.argv[2]))
