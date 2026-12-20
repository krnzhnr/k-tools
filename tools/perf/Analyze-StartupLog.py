# -*- coding: utf-8 -*-
"""Разбор сессионного лога KTools: фазы старта и шторм дочерних процессов.

Читает как JSON Lines, так и текстовый формат (LogFileFormat.Text).
Печатает таблицу фаз (смещение от первого события и дельта от предыдущей фазы)
и сводку process.started по утилитам + суммарные durationMs из process.exit.

Использование:
    python tools/perf/Analyze-StartupLog.py %LOCALAPPDATA%\\KTools\\logs\\ktools_....log
    python tools/perf/Analyze-StartupLog.py <файл> --markers app.started,system.snapshot.completed
    python tools/perf/Analyze-StartupLog.py <файл> --markers app.started system.snapshot.completed
"""

import argparse
import json
import os
import re
import sys
from collections import Counter
from datetime import datetime, timezone

TEXT_RE = re.compile(
    r"^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z)\s+\|\s+([^|]*?)\s+\|\s+([^|]*?)\s+\|\s+(\d+)\s+\|\s+([A-Za-z0-9._-]+)\s+\|\s+([^|]*?)\s+\|\s+(.*)$"
)
LEGACY_RE = re.compile(
    r"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\s+\|\s+(\w+)\s+\|\s+(.*?)\s+\|\s+(.*)$"
)
DUR_RE = re.compile(r"durationMs=([0-9]+(?:\.[0-9]+)?)")
TOOL_RE = re.compile(r"tool=([A-Za-z0-9_.+-]+)")

DEFAULT_MARKERS = [
    # Актуальный формат: eventId.
    "settings.load.completed",
    "app.started",
    "system.snapshot.completed",
    "system.os.detected",
    "system.drive.detected",
    "app.dependencies.checked",
    "encoder.capabilities.detected",
    "encoder.capabilities.init_started",
    "dependency.update_check.started",
    "dependency.update_check.completed",
    "app.update.check_started",
    "app.update.available",
    # Legacy-формат старых сборок: совпадений по тексту сообщений.
    "Запуск приложения",
    "Сведения о системе",
    "Настройки загружены",
    "hevc_nvenc",
    "Доступна более новая версия",
    "Обязательные компоненты",
]


def parse_ts(raw):
    for fmt in ("%Y-%m-%dT%H:%M:%S.%fZ", "%Y-%m-%d %H:%M:%S"):
        try:
            return datetime.strptime(raw, fmt).replace(tzinfo=timezone.utc)
        except ValueError:
            continue
    return None


def fmt_ts(ts):
    return ts.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.") + f"{ts.microsecond // 1000:03d}Z"


def iter_events(path):
    with open(path, encoding="utf-8", errors="replace") as handle:
        for line in handle:
            line = line.lstrip(chr(0xFEFF)).rstrip("\r\n")
            if not line.strip():
                continue
            try:
                obj = json.loads(line)
                ts = parse_ts(obj.get("timestampUtc", ""))
                if ts is None:
                    continue
                yield {
                    "ts": ts,
                    "event": obj.get("eventId", ""),
                    "message": obj.get("message", ""),
                    "duration": obj.get("durationMs"),
                    "tool": obj.get("tool"),
                }
                continue
            except (json.JSONDecodeError, AttributeError):
                pass
            match = TEXT_RE.match(line)
            if not match:
                legacy = LEGACY_RE.match(line)
                if not legacy:
                    continue
                ts = parse_ts(legacy.group(1))
                if ts is None:
                    continue
                yield {"ts": ts, "event": "", "message": legacy.group(4),
                       "duration": None, "tool": None}
                continue
            ts = parse_ts(match.group(1))
            if ts is None:
                continue
            dur = DUR_RE.search(line)
            tool = TOOL_RE.search(line)
            yield {
                "ts": ts,
                "event": match.group(5),
                "message": match.group(7),
                "duration": float(dur.group(1)) if dur else None,
                "tool": tool.group(1) if tool else None,
            }


def match_phase(event, markers):
    """Имя фазы для события или None.

    Одна строка лога даёт не больше одной записи: сначала проверяется EventId,
    иначе строка матчится по legacy-тексту и получает EventId (если он есть) или
    совпавший legacy-ярлык.
    """
    event_id = event["event"]
    message = event["message"]
    if event_id:
        for marker in markers:
            if marker in event_id:
                return event_id
    for marker in markers:
        if marker in message:
            return event_id or marker
    return None


def main():
    parser = argparse.ArgumentParser(description="Фазы старта и процессы из лога KTools.")
    parser.add_argument("log", help="Путь к сессионному ktools_*.log")
    parser.add_argument("--markers", nargs="*", default=None,
                        help="Маркеры фаз через запятую или пробел (eventId или подстроки).")
    args = parser.parse_args()

    if not os.path.isfile(args.log):
        print(f"Файл лога не найден: {args.log}", file=sys.stderr)
        return 1

    markers = []
    for chunk in args.markers or []:
        for marker in chunk.split(","):
            marker = marker.strip()
            if marker:
                markers.append(marker)
    if not markers:
        markers = DEFAULT_MARKERS

    try:
        events = list(iter_events(args.log))
    except OSError as exc:
        print(f"Не удалось прочитать файл лога: {args.log} ({exc})", file=sys.stderr)
        return 1
    if not events:
        print("События не распознаны: неизвестный формат файла.", file=sys.stderr)
        return 1
    events.sort(key=lambda e: e["ts"])
    t0 = events[0]["ts"]
    span = (events[-1]["ts"] - t0).total_seconds()
    print(f"Событий: {len(events)}, диапазон: {fmt_ts(t0)} .. {fmt_ts(events[-1]['ts'])} ({span:.2f} с)")

    phases = []
    prev = None
    for event in events:
        name = match_phase(event, markers)
        if name is None:
            continue
        offset = (event["ts"] - t0).total_seconds()
        delta = offset if prev is None else (event["ts"] - prev).total_seconds()
        phases.append((offset, delta, name))
        prev = event["ts"]

    head_offset = "смещение от первого"
    head_delta = "дельта от предыдущей"
    head_phase = "фаза"
    width_offset = max([len(head_offset)] + [len(f"+{offset:.2f} с") for offset, _, _ in phases])
    width_delta = max([len(head_delta)] + [len(f"+{delta:.2f}") for _, delta, _ in phases])
    print("\nФазы (таблица: смещение от первого события и дельта от предыдущей фазы):")
    print(f"  {head_offset:<{width_offset}}  {head_delta:<{width_delta}}  {head_phase}")
    for offset, delta, name in phases:
        print(f"  {('+' + format(offset, '.2f') + ' с'):<{width_offset}}  {('+' + format(delta, '.2f')):<{width_delta}}  {name}")
    if not phases:
        print("  (ни один маркер не совпал ни с одной строкой лога)")

    started = Counter()
    durations: dict = {}
    for event in events:
        if event["event"] == "process.started":
            started[event["tool"] or "?"] += 1
        elif event["event"] == "process.exit" and event["duration"]:
            durations.setdefault(event["tool"] or "?", []).append(event["duration"])

    print(f"\nЗапуски процессов: {sum(started.values())}")
    for tool, count in started.most_common():
        durs = durations.get(tool, [])
        if durs:
            print(f"  {tool}: запусков {count}, суммарно {sum(durs):.0f} мс, среднее {sum(durs)/len(durs):.0f} мс")
        else:
            print(f"  {tool}: запусков {count}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
