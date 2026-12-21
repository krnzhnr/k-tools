#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Прогон микрозамеров интерфейса KTools (`--selftest-perf`) и сводка медиан.

Запускает KTools.App.exe с `--selftest-perf --selftest-out=<временный json>`
N раз (--runs, по умолчанию 3; --timeout на прогон, по умолчанию 180 с).
Перед каждым прогоном закрывает уже запущенный KTools.App (приложение
односинглтонное): мягко через CloseMainWindow главного окна, а если за 15 с не
закрылся — принудительно `taskkill /F` (как tools/smoke.py убивает зависший
прогон). Исполняемый файл: --exe или поиск как в Measure-Startup.ps1
(установленная копия в Program Files, иначе свежая Release-сборка в
KTools.App/bin: публикация в приоритете, среди равных — свежая по времени).

Отчёт перф-режима (KTools.App/SelfTest/SelfTestRunner.Perf.cs):
    {"Ok": bool, "DurationMs": number,
     "Metrics": [{"Name": str, "Ms": number, "Runs": int, "Detail": str}]}
Агрегируется по Name: в скольких прогонах метрика встретилась, медиана Ms,
минимум, максимум; «деталь (последний)» берётся из последнего прогона.
Записи error.* (упавший сценарий, отчёт при этом Ok=true) в медианы не входят
и печатаются отдельным списком ошибок сценариев. Сбой прогона (нет файла
отчёта, Ok=false, таймаут) скрипт не роняет: прогон учитывается в сводке как
сбойный, его метрики в медианы не попадают, код возврата 1.

Консоль: таблица «метрика | прогонов | медиана мс | мин | макс | деталь».
Файлы: ui-summary-<stamp>.csv и одноимённый .json в tools/perf/results (--out).
Коды возврата: 0 — сбойных прогонов нет, 1 — был сбой прогона либо не найден exe.

Примеры:
    python tools/perf/Measure-Ui.py
    python tools/perf/Measure-Ui.py --runs 5 --timeout 240
    python tools/perf/Measure-Ui.py --exe KTools.App/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/KTools.App.exe
"""

from __future__ import annotations

import argparse
import csv
import json
import os
import statistics
import subprocess
import sys
import tempfile
import time
from datetime import datetime
from pathlib import Path

APP_IMAGE_NAME = "KTools.App.exe"
APP_PROCESS_NAME = "KTools.App"
PERF_FLAG = "--selftest-perf"
OUT_ARGUMENT_PREFIX = "--selftest-out="
SCENARIO_ERROR_PREFIX = "error."
DEFAULT_RUNS = 3
DEFAULT_TIMEOUT_SEC = 180.0
SOFT_CLOSE_TIMEOUT_SEC = 15.0
FORCE_KILL_TIMEOUT_SEC = 5.0
REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_OUT_DIR = Path(__file__).resolve().parent / "results"


def _release_sort_key(path: Path) -> tuple[int, float]:
    """Ключ выбора сборки: публикация раньше обычного bin, свежая раньше старой."""
    in_publish = 0 if "publish" in {part.lower() for part in path.parts} else 1
    try:
        modified = path.stat().st_mtime
    except OSError:
        modified = 0.0
    return (in_publish, -modified)


def resolve_app_exe(hint: Path | None) -> Path | None:
    """Возвращает путь к KTools.App.exe или None.

    Явный --exe не подменяется поиском. Без него порядок как в
    Measure-Startup.ps1: установленная копия в Program Files, затем свежая
    Release-сборка в KTools.App/bin (публикация в приоритете).
    """
    if hint is not None:
        return hint if hint.is_file() else None
    program_files = (
        os.environ.get("ProgramFiles", r"C:\Program Files"),
        os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"),
    )
    for base in program_files:
        installed = Path(base) / "KTools" / APP_IMAGE_NAME
        if installed.is_file():
            return installed
    bin_dir = REPO_ROOT / "KTools.App" / "bin"
    if not bin_dir.is_dir():
        return None
    candidates = [
        path for path in bin_dir.glob(f"**/Release/**/{APP_IMAGE_NAME}") if path.is_file()
    ]
    if not candidates:
        return None
    return min(candidates, key=_release_sort_key)


def _running_app_pids() -> list[int]:
    """PID запущенного KTools.App.exe по выводу tasklist; пусто — не запущен."""
    try:
        done = subprocess.run(
            ["tasklist", "/FI", f"IMAGENAME eq {APP_IMAGE_NAME}", "/FO", "CSV", "/NH"],
            capture_output=True, text=True, errors="replace", timeout=30)
    except (OSError, subprocess.TimeoutExpired):
        return []
    pids: list[int] = []
    for line in done.stdout.splitlines():
        stripped = line.strip()
        # Строка «нет задач» локализована и с кавычки не начинается.
        if not stripped.startswith('"'):
            continue
        try:
            cells = next(csv.reader([stripped]))
        except (csv.Error, StopIteration):
            continue
        if len(cells) < 2 or cells[0].strip().lower() != APP_IMAGE_NAME.lower():
            continue
        try:
            pids.append(int(cells[1]))
        except ValueError:
            continue
    return pids


def _wait_app_exit(timeout: float) -> bool:
    """Ждёт исчезновения процессов KTools.App.exe из списка; True — исчезли."""
    deadline = time.monotonic() + timeout
    while True:
        if not _running_app_pids():
            return True
        if time.monotonic() >= deadline:
            return False
        time.sleep(0.3)


def stop_running_app() -> bool:
    """Закрывает уже запущенный KTools.App; True — экземпляр был и закрыт.

    Сначала мягко: CloseMainWindow главного окна (как Measure-Startup.ps1),
    чтобы приложение завершилось штатно; если за SOFT_CLOSE_TIMEOUT_SEC оно не
    закрылось — принудительно `taskkill /F`, как tools/smoke.py убивает
    зависший прогон.
    """
    if not _running_app_pids():
        return False
    try:
        subprocess.run(
            ["powershell", "-NoProfile", "-Command",
             f"Get-Process -Name '{APP_PROCESS_NAME}' -ErrorAction SilentlyContinue | "
             "ForEach-Object { $null = $_.CloseMainWindow() }"],
            capture_output=True, text=True, errors="replace", timeout=30)
    except (OSError, subprocess.TimeoutExpired):
        pass
    if _wait_app_exit(SOFT_CLOSE_TIMEOUT_SEC):
        return True
    try:
        subprocess.run(
            ["taskkill", "/F", "/IM", APP_IMAGE_NAME],
            capture_output=True, text=True, errors="replace", timeout=30)
    except (OSError, subprocess.TimeoutExpired):
        pass
    _wait_app_exit(FORCE_KILL_TIMEOUT_SEC)
    return True


def _number(value: object) -> float | None:
    """Числовое значение как float; bool и нечисловые значения — None."""
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        return None
    return float(value)


def _read_report(path: Path) -> tuple[dict | None, str]:
    """Читает JSON-отчёт; возвращает (данные, текст ошибки)."""
    try:
        text = path.read_text(encoding="utf-8-sig")
    except OSError as exc:
        return None, f"не удалось прочитать отчёт: {exc}"
    try:
        data = json.loads(text)
    except json.JSONDecodeError as exc:
        return None, f"некорректный JSON отчёта: строка {exc.lineno}, {exc.msg}"
    if not isinstance(data, dict):
        return None, f"ожидался JSON-объект, получено {type(data).__name__}"
    return data, ""


def _report_metrics(report: dict) -> list[dict]:
    """Метрики отчёта: только записи с именем и числовой длительностью."""
    raw = report.get("Metrics")
    if not isinstance(raw, list):
        return []
    metrics: list[dict] = []
    for item in raw:
        if not isinstance(item, dict):
            continue
        name = item.get("Name")
        ms = _number(item.get("Ms"))
        if not name or ms is None:
            continue
        runs = _number(item.get("Runs"))
        detail = item.get("Detail")
        metrics.append({
            "Name": str(name),
            "Ms": ms,
            "Runs": int(runs) if runs is not None else 0,
            "Detail": str(detail) if detail is not None else "",
        })
    return metrics


def _is_scenario_error(metric: dict) -> bool:
    return metric["Name"].lower().startswith(SCENARIO_ERROR_PREFIX)


def _ok_false_note(errors: list[dict]) -> str:
    """Краткая причина прогона с Ok=false (первая запись error.*, если есть)."""
    if not errors:
        return "отчёт помечен Ok=false"
    first = errors[0]
    return f"отчёт помечен Ok=false ({first['Name']}: {_one_line(first['Detail'])})"


def run_once(exe: Path, index: int, timeout: float) -> dict:
    """Один прогон --selftest-perf; сбой возвращается в записи, не бросается."""
    report_path = Path(tempfile.gettempdir()) / f"ktools-perf-{os.getpid()}-{index}.json"
    try:
        report_path.unlink()
    except OSError:
        pass

    previously_running = stop_running_app()
    record: dict = {
        "Index": index,
        "Ok": False,
        "ExitCode": None,
        "ElapsedSec": 0.0,
        "DurationMs": None,
        "Note": "",
        "ReportPath": None,
        "Metrics": [],
        "ScenarioErrors": [],
        "StoppedPrevious": previously_running,
    }

    started = time.monotonic()
    try:
        process = subprocess.Popen(
            [str(exe), PERF_FLAG, f"{OUT_ARGUMENT_PREFIX}{report_path}"],
            cwd=str(exe.parent))
    except OSError as exc:
        record["Note"] = f"не удалось запустить процесс: {exc}"
        return record

    try:
        exit_code = process.wait(timeout=timeout)
    except subprocess.TimeoutExpired:
        process.kill()
        try:
            process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            pass
        record["ElapsedSec"] = round(time.monotonic() - started, 2)
        record["Note"] = f"таймаут {timeout:g} с — процесс убит"
        if report_path.is_file():
            record["ReportPath"] = str(report_path)
        return record

    record["ExitCode"] = exit_code
    record["ElapsedSec"] = round(time.monotonic() - started, 2)
    if not report_path.is_file():
        record["Note"] = f"отчёт не записан (код {exit_code}, {record['ElapsedSec']:g} с)"
        return record

    report, error = _read_report(report_path)
    if report is None:
        record["ReportPath"] = str(report_path)  # файл оставляем для разбора
        record["Note"] = error
        return record

    record["DurationMs"] = _number(report.get("DurationMs"))
    metrics = _report_metrics(report)
    record["Metrics"] = [metric for metric in metrics if not _is_scenario_error(metric)]
    record["ScenarioErrors"] = [metric for metric in metrics if _is_scenario_error(metric)]

    if not report.get("Ok"):
        record["ReportPath"] = str(report_path)
        record["Note"] = _ok_false_note(record["ScenarioErrors"])
        return record

    try:
        report_path.unlink()  # отчёт разобран — временный файл больше не нужен
    except OSError:
        pass
    record["Ok"] = True
    return record


def aggregate(records: list[dict]) -> tuple[list[dict], list[dict], dict]:
    """Сводит метрики успешных прогонов по Name в порядке первого появления.

    Возвращает (строки таблицы, ошибки сценариев по прогонам, итоги). Метрики
    сбойных прогонов в медианы не попадают: прогон с Ok=false — это сбой
    раннера, его числа не замер.
    """
    order: list[str] = []
    samples: dict[str, list[float]] = {}
    details: dict[str, str] = {}
    scenario_errors: list[dict] = []
    durations: list[float] = []
    ok_runs = 0
    failed_runs = 0

    for record in records:
        if not record["Ok"]:
            failed_runs += 1
            continue  # причина сбоя прогона уже в Note (первая error.*), второй раз не печатаем
        ok_runs += 1
        for error in record["ScenarioErrors"]:
            scenario_errors.append({
                "Run": record["Index"],
                "Name": error["Name"],
                "Detail": error["Detail"],
            })
        if record["DurationMs"] is not None:
            durations.append(record["DurationMs"])
        for metric in record["Metrics"]:
            name = metric["Name"]
            if name not in samples:
                order.append(name)
                samples[name] = []
            samples[name].append(metric["Ms"])
            details[name] = metric["Detail"]

    rows: list[dict] = []
    for name in order:
        values = samples[name]
        rows.append({
            "Metric": name,
            "N": len(values),
            "MedianMs": round(statistics.median(values), 2),
            "MinMs": round(min(values), 2),
            "MaxMs": round(max(values), 2),
            "Detail": details[name],
        })

    totals = {
        "Runs": len(records),
        "OkRuns": ok_runs,
        "FailedRuns": failed_runs,
        "MedianDurationMs": round(statistics.median(durations), 2) if durations else None,
        "Metrics": len(rows),
        "ScenarioErrors": len(scenario_errors),
    }
    return rows, scenario_errors, totals


def _fmt_number(value: float) -> str:
    """Число для печати: целое без дробной части, иначе до двух знаков."""
    rounded = round(float(value), 2)
    if rounded.is_integer():
        return str(int(rounded))
    if round(rounded, 1) == rounded:
        return f"{rounded:.1f}"
    return f"{rounded:.2f}"


def _one_line(text: str) -> str:
    """Текст детали в одну строку (переводы строк — в пробелы)."""
    return text.replace("\r\n", " ").replace("\n", " ").replace("\r", " ")


def print_summary(rows: list[dict], scenario_errors: list[dict], totals: dict,
                  records: list[dict]) -> None:
    """Печатает таблицу метрик, сводку и списки сбоев."""
    headers = ["МЕТРИКА", "ПРОГОНОВ", "МЕДИАНА, мс", "МИН, мс", "МАКС, мс", "ДЕТАЛЬ"]
    table = [
        [
            row["Metric"],
            str(row["N"]),
            _fmt_number(row["MedianMs"]),
            _fmt_number(row["MinMs"]),
            _fmt_number(row["MaxMs"]),
            _one_line(row["Detail"]),
        ]
        for row in rows
    ]
    widths = [len(header) for header in headers]
    for cells in table:
        for index, cell in enumerate(cells):
            widths[index] = max(widths[index], len(cell))

    def format_row(cells: list[str]) -> str:
        parts = [f"{cells[0]:<{widths[0]}}"]
        for index in range(1, len(cells) - 1):
            parts.append(f"{cells[index]:>{widths[index]}}")
        parts.append(f"{cells[-1]:<{widths[-1]}}")
        return "  ".join(parts).rstrip()

    print(format_row(headers))
    for cells in table:
        print(format_row(cells))
    if not table:
        print("(метрик нет: ни один прогон не завершился успешно)")

    print()
    print(
        f"Прогонов: {totals['Runs']}, успешных: {totals['OkRuns']}, "
        f"сбойных: {totals['FailedRuns']}"
    )
    median_duration = totals["MedianDurationMs"]
    if median_duration is None:
        print("Медиана общей длительности прогона: н/д")
    else:
        print(
            f"Медиана общей длительности прогона: {_fmt_number(median_duration)} мс "
            f"({median_duration / 1000:.1f} с)"
        )

    failed = [record for record in records if not record["Ok"]]
    if failed:
        print("СБОЙНЫЕ ПРОГОНЫ:")
        for record in failed:
            suffix = f" (отчёт: {record['ReportPath']})" if record["ReportPath"] else ""
            print(f"  прогон {record['Index']}: {_one_line(record['Note'])}{suffix}")
    if scenario_errors:
        print("ОШИБКИ СЦЕНАРИЕВ:")
        for error in scenario_errors:
            print(f"  прогон {error['Run']}: {error['Name']} — {_one_line(error['Detail'])}")
    if not failed and not scenario_errors:
        print("Ошибок сценариев: нет")
    print("ВЕРДИКТ:", "ПРОЙДЕН" if not failed else f"ЕСТЬ СБОЙНЫЕ ПРОГОНЫ ({len(failed)})")


def write_outputs(out_dir: Path, stamp: str, exe: Path, runs_requested: int,
                  timeout: float, rows: list[dict], scenario_errors: list[dict],
                  totals: dict, records: list[dict]) -> tuple[Path, Path]:
    """Пишет CSV и JSON сводки; возвращает пути файлов."""
    out_dir.mkdir(parents=True, exist_ok=True)
    csv_path = out_dir / f"ui-summary-{stamp}.csv"
    json_path = out_dir / f"ui-summary-{stamp}.json"

    with csv_path.open("w", encoding="utf-8", newline="") as handle:
        writer = csv.writer(handle, lineterminator="\n")
        writer.writerow(["Metric", "N", "MedianMs", "MinMs", "MaxMs", "Detail"])
        for row in rows:
            writer.writerow([
                row["Metric"],
                row["N"],
                _fmt_number(row["MedianMs"]),
                _fmt_number(row["MinMs"]),
                _fmt_number(row["MaxMs"]),
                row["Detail"],
            ])

    payload = {
        "Metadata": {
            "Tool": "tools/perf/Measure-Ui.py",
            "GeneratedAt": datetime.now().astimezone().isoformat(timespec="seconds"),
            "Stamp": stamp,
            "Exe": str(exe),
            "RequestedRuns": runs_requested,
            "TimeoutSec": timeout,
        },
        "Summary": rows,
        "Totals": totals,
        "ScenarioErrors": scenario_errors,
        "RunList": [
            {
                "Run": record["Index"],
                "Ok": record["Ok"],
                "ExitCode": record["ExitCode"],
                "ElapsedSec": record["ElapsedSec"],
                "DurationMs": record["DurationMs"],
                "Metrics": len(record["Metrics"]),
                "ScenarioErrors": len(record["ScenarioErrors"]),
                "Note": record["Note"],
                "ReportPath": record["ReportPath"],
            }
            for record in records
        ],
    }
    json_path.write_text(
        json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return csv_path, json_path


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Прогон KTools.App --selftest-perf N раз и сводка медиан метрик.")
    parser.add_argument("--exe", type=Path, default=None,
                        help="путь к KTools.App.exe (по умолчанию — поиск как в Measure-Startup.ps1).")
    parser.add_argument("--runs", type=int, default=DEFAULT_RUNS,
                        help=f"число прогонов (по умолчанию {DEFAULT_RUNS}).")
    parser.add_argument("--timeout", type=float, default=DEFAULT_TIMEOUT_SEC,
                        help=f"лимит на один прогон, секунды (по умолчанию {DEFAULT_TIMEOUT_SEC:g}).")
    parser.add_argument("--out", type=Path, default=DEFAULT_OUT_DIR,
                        help=f"каталог для CSV/JSON сводки (по умолчанию: {DEFAULT_OUT_DIR}).")
    args = parser.parse_args(argv)

    if args.runs < 1:
        print("Число прогонов должно быть не меньше 1.", file=sys.stderr)
        return 1
    if args.timeout <= 0:
        print("Таймаут должен быть положительным.", file=sys.stderr)
        return 1

    exe = resolve_app_exe(args.exe)
    if exe is None:
        if args.exe is not None:
            print(f"Исполняемый файл не найден: {args.exe}", file=sys.stderr)
        else:
            print(
                "KTools.App.exe не найден: нет установленной копии в Program Files "
                "и нет Release-сборки в KTools.App/bin. Укажите --exe.",
                file=sys.stderr)
        return 1

    print(f"EXE: {exe}")
    print(f"Прогонов: {args.runs}, лимит на прогон: {args.timeout:g} с")

    records: list[dict] = []
    for index in range(1, args.runs + 1):
        record = run_once(exe, index, args.timeout)
        records.append(record)
        if record["Ok"]:
            duration_text = (
                f"{_fmt_number(record['DurationMs'])} мс"
                if record["DurationMs"] is not None else "н/д"
            )
            print(
                f"Прогон {index}: ок, длительность {duration_text}, "
                f"метрик {len(record['Metrics'])}, "
                f"ошибок сценариев {len(record['ScenarioErrors'])}"
            )
        else:
            print(f"Прогон {index}: СБОЙ — {_one_line(record['Note'])}")

    rows, scenario_errors, totals = aggregate(records)
    print()
    print_summary(rows, scenario_errors, totals, records)

    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    csv_path, json_path = write_outputs(
        args.out, stamp, exe, args.runs, args.timeout, rows, scenario_errors, totals, records)
    print()
    print(f"CSV:  {csv_path}")
    print(f"JSON: {json_path}")
    return 1 if totals["FailedRuns"] else 0


if __name__ == "__main__":
    sys.exit(main())
