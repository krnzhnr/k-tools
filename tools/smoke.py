#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Смоук-прогон KTools на живом приложении.

Запускает KTools.App.exe с --selftest: приложение стартует обычным путём,
сценарий дважды проходит «панель скрипта → главная», затем сдаёт файл в очередь
тем же методом, что и дроп, и ждёт фоновый анализ дорожек. Результат — JSON-отчёт,
код выхода 0/1.

Примеры:
    python tools/smoke.py                     # Debug-сборка из репозитория
    python tools/smoke.py --exe "...exe" --timeout 300
    python tools/smoke.py --report smoke.json
"""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import tempfile
import time
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_RELATIVE_EXE = Path("KTools.App/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/KTools.App.exe")


def default_exe() -> Path:
    return REPO_ROOT / DEFAULT_RELATIVE_EXE


def run_smoke(exe: Path, timeout: float, full: bool = False) -> tuple[int, dict | None, str]:
    report_path = Path(tempfile.gettempdir()) / f"ktools-selftest-{os.getpid()}.json"
    if report_path.exists():
        report_path.unlink()

    if not exe.exists():
        return 2, None, f"исполняемый файл не найден: {exe}"

    started = time.monotonic()
    args = [str(exe), "--selftest", f"--selftest-out={report_path}"]
    if full:
        args.append("--selftest-full")
    process = subprocess.Popen(
        args,
        cwd=str(exe.parent),
    )

    try:
        process.wait(timeout=timeout)
    except subprocess.TimeoutExpired:
        process.kill()
        return 3, None, f"прогон не завершился за {timeout:.0f} с (процесс убит)"

    elapsed = time.monotonic() - started
    if not report_path.exists():
        return 4, None, f"приложение завершилось без отчёта (код {process.returncode}, {elapsed:.1f} с)"

    report = json.loads(report_path.read_text(encoding="utf-8"))
    code = 0 if report.get("Ok") else 1
    return code, report, f"длительность {elapsed:.1f} с"


def print_report(report: dict) -> None:
    print(f"{'ШАГ':<14} {'ИТОГ':<6} {'мс':>6}  ДЕТАЛИ")
    for step in report.get("Steps", []):
        status = "ok" if step.get("Ok") else "FAIL"
        print(f"{step.get('Name', '?'):<14} {status:<6} {step.get('DurationMs', 0):>6}  {step.get('Detail', '')}")
    print()
    print("ВЕРДИКТ:", "ПРОЙДЕН" if report.get("Ok") else "УПАЛ")


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description="Смоук-прогон KTools на живом приложении")
    parser.add_argument("--exe", type=Path, default=default_exe(), help="путь к KTools.App.exe")
    parser.add_argument("--timeout", type=float, default=180.0, help="лимит на весь прогон, секунды")
    parser.add_argument("--full", action="store_true", help="полный обход настроек (все скрипты, минуты)")
    parser.add_argument("--report", type=Path, default=None, help="куда сохранить JSON-отчёт")
    parser.add_argument("--quiet", action="store_true", help="печатать только вердикт")
    args = parser.parse_args(argv)

    code, report, note = run_smoke(args.exe, args.timeout, args.full)

    if report is None:
        print(f"СМОУК НЕ ВЫПОЛНЕН: {note}", file=sys.stderr)
        return code

    if args.report:
        args.report.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")

    if not args.quiet:
        print_report(report)
        print(note)
    else:
        print("ПРОЙДЕН" if report.get("Ok") else "УПАЛ")

    return code


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
