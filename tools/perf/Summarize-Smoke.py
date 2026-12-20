# -*- coding: utf-8 -*-
"""Сводка длительностей шагов смоука по нескольким JSON-отчётам.

Читает JSON-отчёты `tools/smoke.py --report` (формат: {"Ok": bool,
"DurationMs": number, "Steps": [{"Name", "Ok", "DurationMs", "Detail"}, ...]})
и печатает таблицу по шагам в порядке первого появления: число прогонов,
медиана, минимум, максимум длительности шага и доля успешных прогонов.
Внизу — сводка по отчётам: число отчётов, медиана общей длительности,
число упавших шагов и итог Ok. Результат сохраняется в CSV и JSON в --out.

Аргументы с `*` раскрываются через Python glob (оболочка маску не раскрывает).
Устойчивость: отчёт без Steps или с пустым списком не роняет расчёт; шаг,
встретившийся не во всех отчётах, получает честное N; нечисловое DurationMs
считается нулём (как в tools/smoke.py).

Примеры:
    python tools/perf/Summarize-Smoke.py report1.json report2.json
    python tools/perf/Summarize-Smoke.py "reports/smoke-*.json" --label before
    python tools/perf/Summarize-Smoke.py smoke.json --out tools/perf/results
"""

from __future__ import annotations

import argparse
import csv
import glob
import json
import os
import re
import statistics
import sys
from datetime import datetime
from pathlib import Path

DEFAULT_OUT_DIR = Path(__file__).resolve().parent / "results"
UNSAFE_NAME_RE = re.compile(r'[<>:"/\\|?*\s]+')


def _report_steps(report: dict) -> list[dict]:
    """Шаги отчёта-словаря; отсутствие или не-список Steps — пустой список."""
    steps = report.get("Steps")
    if not isinstance(steps, list):
        return []
    return [step for step in steps if isinstance(step, dict)]


def _step_name(step: dict) -> str:
    """Имя шага; при отсутствии — «?», как в tools/smoke.py."""
    name = step.get("Name")
    return str(name) if name else "?"


def _step_duration_ms(step: dict) -> int:
    """Длительность шага в мс; нечисловое значение считается нулём (как smoke.py)."""
    duration = step.get("DurationMs", 0)
    return int(duration) if isinstance(duration, (int, float)) else 0


def _report_duration_ms(report: dict) -> float | None:
    """Общая длительность отчёта в мс или None, если значения нет/оно нечисловое."""
    duration = report.get("DurationMs")
    if isinstance(duration, (int, float)):
        return float(duration)
    return None


def _fmt_number(value: float) -> str:
    """Число для печати: целое без дробной части, иначе один знак после запятой."""
    if float(value).is_integer():
        return str(int(value))
    return f"{value:.1f}"


def _expand_paths(arguments: list[str]) -> tuple[list[str], list[str]]:
    """Раскрывает glob-маски и проверяет существование файлов.

    Возвращает (найденные пути без дублей в порядке аргументов, тексты ошибок).
    """
    paths: list[str] = []
    seen: set[str] = set()
    errors: list[str] = []
    for argument in arguments:
        if "*" in argument:
            matches = sorted(glob.glob(argument))
            if not matches:
                errors.append(f"По маске ничего не найдено: {argument}")
                continue
            candidates = matches
        else:
            if not os.path.isfile(argument):
                errors.append(f"Файл отчёта не найден: {argument}")
                continue
            candidates = [argument]
        for candidate in candidates:
            key = os.path.normcase(os.path.abspath(candidate))
            if key in seen:
                continue
            seen.add(key)
            paths.append(candidate)
    return paths, errors


def _load_reports(paths: list[str]) -> tuple[list[dict], list[str]]:
    """Загружает JSON-отчёты; возвращает (отчёты с путём, тексты ошибок)."""
    loaded: list[dict] = []
    errors: list[str] = []
    for path in paths:
        try:
            text = Path(path).read_text(encoding="utf-8-sig")
        except OSError as exc:
            errors.append(f"Не удалось прочитать отчёт {path}: {exc}")
            continue
        try:
            data = json.loads(text)
        except json.JSONDecodeError as exc:
            errors.append(f"Некорректный JSON в {path}: строка {exc.lineno}, {exc.msg}")
            continue
        if not isinstance(data, dict):
            errors.append(f"Отчёт {path}: ожидался JSON-объект, получено {type(data).__name__}")
            continue
        loaded.append({"Path": path, "Data": data})
    return loaded, errors


def _aggregate(reports: list[dict]) -> tuple[list[dict], dict]:
    """Сводит шаги по отчётам в порядке первого появления и итоговые числа."""
    order: list[str] = []
    durations: dict[str, list[int]] = {}
    ok_counts: dict[str, int] = {}
    failed_steps = 0
    total_steps = 0
    ok_reports = 0
    report_durations: list[float] = []
    report_rows: list[dict] = []

    for entry in reports:
        data = entry["Data"]
        steps = _report_steps(data)
        is_ok = bool(data.get("Ok"))
        if is_ok:
            ok_reports += 1
        duration = _report_duration_ms(data)
        if duration is not None:
            report_durations.append(duration)
        failed_here: list[str] = []
        for step in steps:
            name = _step_name(step)
            if name not in durations:
                order.append(name)
                durations[name] = []
                ok_counts[name] = 0
            durations[name].append(_step_duration_ms(step))
            if step.get("Ok"):
                ok_counts[name] += 1
            else:
                failed_steps += 1
                failed_here.append(name)
        total_steps += len(steps)
        report_rows.append({
            "Path": entry["Path"],
            "FileName": os.path.basename(entry["Path"]),
            "Ok": is_ok,
            "DurationMs": duration,
            "Steps": len(steps),
            "FailedSteps": failed_here,
        })

    rows: list[dict] = []
    for name in order:
        values = durations[name]
        rows.append({
            "Step": name,
            "N": len(values),
            "MedianMs": statistics.median(values),
            "MinMs": min(values),
            "MaxMs": max(values),
            "OkCount": ok_counts[name],
        })

    totals = {
        "Reports": len(reports),
        "OkReports": ok_reports,
        "FailedReports": len(reports) - ok_reports,
        "MedianDurationMs": statistics.median(report_durations) if report_durations else None,
        "TotalSteps": total_steps,
        "FailedSteps": failed_steps,
    }
    return rows, totals | {"ReportRows": report_rows}


def _print_table(rows: list[dict], totals: dict) -> None:
    """Печатает таблицу шагов и сводку в консоль."""
    headers = ["ШАГ", "ПРОГОНОВ", "МЕДИАНА, мс", "МИН, мс", "МАКС, мс", "ДОЛЯ OK"]
    table: list[list[str]] = []
    for row in rows:
        table.append([
            row["Step"],
            str(row["N"]),
            _fmt_number(row["MedianMs"]),
            _fmt_number(row["MinMs"]),
            _fmt_number(row["MaxMs"]),
            f"{row['OkCount']}/{row['N']}",
        ])

    widths = [len(header) for header in headers]
    for cells in table:
        for index, cell in enumerate(cells):
            widths[index] = max(widths[index], len(cell))

    def format_row(cells: list[str]) -> str:
        parts = [f"{cells[0]:<{widths[0]}}"]
        for index in range(1, len(cells)):
            parts.append(f"{cells[index]:>{widths[index]}}")
        return "  ".join(parts)

    print(format_row(headers))
    for cells in table:
        print(format_row(cells))
    if not table:
        print("(шагов нет: ни в одном отчёте нет Steps)")

    print()
    print(f"Отчётов: {totals['Reports']}, итог Ok: {totals['OkReports']}/{totals['Reports']}")
    median_duration = totals["MedianDurationMs"]
    if median_duration is None:
        print("Медиана общей длительности: н/д (нет числовых DurationMs)")
    else:
        print(
            f"Медиана общей длительности: {_fmt_number(median_duration)} мс "
            f"({median_duration / 1000:.1f} с)"
        )
    print(
        f"Упавших шагов: {totals['FailedSteps']} из {totals['TotalSteps']} "
        f"(проваленных отчётов: {totals['FailedReports']})"
    )


def _safe_label(label: str) -> str:
    """Безопасная для имени файла метка."""
    cleaned = UNSAFE_NAME_RE.sub("_", label).strip("_.")
    return cleaned or "label"


def _write_outputs(out_dir: Path, base_name: str, stamp: str, label: str | None,
                   rows: list[dict], totals: dict, report_rows: list[dict]) -> tuple[Path, Path]:
    """Пишет CSV и JSON сводки; возвращает пути файлов."""
    out_dir.mkdir(parents=True, exist_ok=True)
    csv_path = out_dir / f"{base_name}.csv"
    json_path = out_dir / f"{base_name}.json"

    with csv_path.open("w", encoding="utf-8", newline="") as handle:
        writer = csv.writer(handle, lineterminator="\n")
        writer.writerow(["Step", "N", "MedianMs", "MinMs", "MaxMs", "OkCount"])
        for row in rows:
            writer.writerow([
                row["Step"],
                row["N"],
                _fmt_number(row["MedianMs"]),
                _fmt_number(row["MinMs"]),
                _fmt_number(row["MaxMs"]),
                row["OkCount"],
            ])

    payload = {
        "Metadata": {
            "Tool": "tools/perf/Summarize-Smoke.py",
            "GeneratedAt": datetime.now().astimezone().isoformat(timespec="seconds"),
            "Stamp": stamp,
            "Label": label,
            "Reports": len(report_rows),
        },
        "Summary": rows,
        "Totals": {
            "Reports": totals["Reports"],
            "OkReports": totals["OkReports"],
            "FailedReports": totals["FailedReports"],
            "MedianDurationMs": totals["MedianDurationMs"],
            "TotalSteps": totals["TotalSteps"],
            "FailedSteps": totals["FailedSteps"],
        },
        "ReportList": report_rows,
    }
    json_path.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return csv_path, json_path


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Сводка длительностей шагов смоука по JSON-отчётам tools/smoke.py --report."
    )
    parser.add_argument("reports", nargs="+",
                        help="Пути к JSON-отчётам смоука или маска с «*» (раскрывается через glob).")
    parser.add_argument("--label", default=None, help="Метка сводки для имени файлов (например, before/after).")
    parser.add_argument("--out", type=Path, default=DEFAULT_OUT_DIR,
                        help=f"Каталог для CSV/JSON сводки (по умолчанию: {DEFAULT_OUT_DIR}).")
    args = parser.parse_args(argv)

    paths, errors = _expand_paths(args.reports)
    if paths:
        reports, load_errors = _load_reports(paths)
        errors.extend(load_errors)
    else:
        reports = []
    if errors:
        for message in errors:
            print(message, file=sys.stderr)
        return 1
    if not reports:
        print("Не передан ни один отчёт смоука.", file=sys.stderr)
        return 1

    rows, totals = _aggregate(reports)
    report_rows = totals.pop("ReportRows")
    _print_table(rows, totals)

    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    prefix = _safe_label(args.label) if args.label else stamp
    base_name = f"smoke-summary-{prefix}-{stamp}"
    csv_path, json_path = _write_outputs(
        args.out, base_name, stamp, args.label, rows, totals, report_rows
    )
    print()
    print(f"CSV:  {csv_path}")
    print(f"JSON: {json_path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
