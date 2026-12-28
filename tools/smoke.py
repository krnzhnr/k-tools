#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Смоук-прогон KTools на живом приложении.

Запускает KTools.App.exe с --selftest: приложение стартует обычным путём,
проходит шаги самотеста (навигация, настройки, страницы, диалоги, негативные
проверки) и пишет JSON-отчёт. Скрипт печатает таблицу шагов со сводкой и
строками о провалах. Коды выхода: 0 — отчёт успешен и все шаги ok, 1 — есть
проваленный шаг или отчёт не успешен, 2 — не найден exe, 3 — таймаут прогона,
4 — приложение завершилось без отчёта.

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
MIN_STEP_NAME_WIDTH = 14


def default_exe() -> Path:
    return REPO_ROOT / DEFAULT_RELATIVE_EXE


def _report_steps(report: dict) -> list[dict]:
    """Шаги отчёта, пригодные для чтения: список словарей (иное — пустой список)."""
    steps = report.get("Steps")
    if not isinstance(steps, list):
        return []
    return [step for step in steps if isinstance(step, dict)]


def _step_name(step: dict) -> str:
    """Имя шага в отчёте; при отсутствии — «?», как печаталось раньше."""
    name = step.get("Name")
    return str(name) if name else "?"


def _step_duration_ms(step: dict) -> int:
    """Длительность шага в миллисекундах; нечисловое значение считается нулём."""
    duration = step.get("DurationMs", 0)
    return int(duration) if isinstance(duration, (int, float)) else 0


def _is_passed(report: dict) -> bool:
    """Итог прогона: отчёт в целом успешен и ни один шаг не помечен FAIL."""
    return bool(report.get("Ok")) and all(step.get("Ok") for step in _report_steps(report))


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
    # Копия из worktree — неосновная: без флага приложение покажет модальный диалог
    # «Запущена не основная копия» и смоук зависнет.
    env = os.environ.copy()
    env["KTOOLS_ALLOW_SECONDARY"] = "1"
    process = subprocess.Popen(
        args,
        cwd=str(exe.parent),
        env=env,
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
    code = 0 if _is_passed(report) else 1
    return code, report, f"длительность {elapsed:.1f} с"


def print_report(report: dict, full: bool | None = None) -> None:
    """Печатает таблицу шагов, сводку и строки о провалах.

    Ширина колонки «ШАГ» берётся по самому длинному имени шага (не уже 14),
    поэтому длинные имена вроде «workpanel-controls» не сдвигают остальные колонки.
    Параметр ``full`` добавляет в сводку режим обхода (``--full``); без него режим
    не печатается, чтобы одиночный вызов по сохранённому отчёту оставался прежним.
    """
    steps = _report_steps(report)
    names = [_step_name(step) for step in steps]
    statuses = ["ok" if step.get("Ok") else "FAIL" for step in steps]
    durations = [_step_duration_ms(step) for step in steps]
    details = [str(step.get("Detail", "") or "") for step in steps]

    name_width = max([MIN_STEP_NAME_WIDTH, len("ШАГ"), *(len(name) for name in names)])
    status_width = max([len("ИТОГ"), *(len(status) for status in statuses)])
    ms_width = max([6, *(len(str(duration)) for duration in durations)])

    print(f"{'ШАГ':<{name_width}} {'ИТОГ':<{status_width}} {'мс':>{ms_width}}  ДЕТАЛИ")
    for name, status, duration, detail in zip(names, statuses, durations, details):
        one_line = detail.replace("\r\n", " ").replace("\n", " ")
        print(f"{name:<{name_width}} {status:<{status_width}} {duration:>{ms_width}}  {one_line}")

    failed = [index for index, step in enumerate(steps) if not step.get("Ok")]
    duration_ms = report.get("DurationMs")
    duration_text = f"{duration_ms / 1000:.1f} с" if isinstance(duration_ms, (int, float)) else "н/д"
    summary = (
        f"шагов: {len(steps)}, успешно: {len(steps) - len(failed)}, "
        f"провалено: {len(failed)}, длительность: {duration_text}"
    )
    if full is not None:
        summary += f", режим: {'полный' if full else 'краткий'}"

    print()
    print(summary)
    if failed:
        print("ПРОВАЛЫ:")
        for index in failed:
            print(f"  {names[index]}: {details[index]}")
    print()
    print("ВЕРДИКТ:", "ПРОЙДЕН" if _is_passed(report) else "УПАЛ")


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
        print_report(report, full=args.full)
        print(note)
    else:
        print("ПРОЙДЕН" if _is_passed(report) else "УПАЛ")

    return code


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
