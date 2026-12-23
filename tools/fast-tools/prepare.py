"""Подготовить каталог стенда из локальных файлов без сети и установки в PATH."""
import argparse
import hashlib
import io
from pathlib import Path
import zipfile


def checked(path, digest):
    data = path.read_bytes()
    if hashlib.sha256(data).hexdigest().upper() != digest:
        raise ValueError(f"Unexpected SHA-256 for {path.name}")
    return data


def prepare():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--rtk-zip", type=Path)
    parser.add_argument("--fd-zip", type=Path)
    parser.add_argument("--rg-exe", type=Path)
    parser.add_argument("--candidates", type=Path, help="Каталог с пятью исходными файлами релизов")
    args = parser.parse_args()
    if not any((args.rtk_zip, args.fd_zip, args.rg_exe, args.candidates)):
        parser.error("Supply at least one local file")
    files = {}
    if args.candidates:
        for name, tag, digest in (
            ("dust", "1.2.8", "ADFBDAB0765C72E5E3A8C43AE9E92F4076CDB30C6364B68817301FB85FE44ECD"),
            ("diskus", "0.9.0", "61F595B5B360E6689EEE3A1913ECD1E7D266AFCEED0A6AD792D7DF75C8BF3FDE"),
            ("dua", "3.2.0", "08DB5438AAFA1FFF8CF73EAF67CFB89CE4A164D3B7D0E8357DCCD57489BF65DB"),
            ("hyperfine", "2.0.0", "3DEC51ACEE1060908E67948838D6BC0A7AACDE0774ACEBFA4AFB220DCF0BC078")
        ):
            data = checked(args.candidates / f"{name}-v{tag}-x86_64-pc-windows-msvc.zip", digest)
            with zipfile.ZipFile(io.BytesIO(data)) as archive:
                entry, = [item for item in archive.namelist() if Path(item).name == name + ".exe"]
                files[name + ".exe"] = archive.read(entry)
        files["jaq.exe"] = checked(args.candidates / "jaq-x86_64-pc-windows-msvc.exe",
                                   "81DB75319013C11236BAF0F71F371F53E1B794E0A1333546E0FC96147822A7AD")
    if args.rtk_zip:
        data = checked(args.rtk_zip, "CF37502DBBC57591600469164729770D8669CE59BEAA15862E6A92F4C3644EE4")
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            files["rtk.exe"] = archive.read("rtk.exe")
    if args.fd_zip:
        data = checked(args.fd_zip, "7EDAC75EF96B7E9A01EBB251A21EE86EA365A09ADCFB865F1EC3346A906153B6")
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            files["fd.exe"] = archive.read("fd-v10.5.2-x86_64-pc-windows-msvc/fd.exe")
    if args.rg_exe:
        files["rg.exe"] = checked(args.rg_exe, "26402B94F1A2B8EBEEBD3585E23CAD276F93E9885B4493F4B63E2536087565C2")
    args.destination.mkdir(parents=True, exist_ok=True)
    for name, data in files.items():
        with (args.destination / name).open("xb") as output:
            output.write(data)
        print(name, hashlib.sha256(data).hexdigest().upper())


if __name__ == "__main__":
    prepare()
