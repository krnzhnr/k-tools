# Инструменты замеров производительности

Набор для одинаковых замеров старта и изменений производительности. Итоговые
таблицы и отчёты — в GitHub issue #169
(https://github.com/krnzhnr/k-tools/issues/169).
Все пути — относительно корня репозитория. Python запускать через `python`
(на этой машине 3.14.9; `py -3` — 3.12.10).

## Требование к кодировке PowerShell-скриптов

Все `.ps1` в репозитории хранятся только в UTF-8 **с BOM**: PowerShell 5.1 без
BOM читает UTF-8 как ANSI и падает с `ParserError` на русских строках.
Запуск:

```powershell
powershell -ExecutionPolicy Bypass -File tools/perf/Measure-Startup.ps1 -Runs 5
```

Тот же скрипт можно запускать под `pwsh` 7.7.1 — BOM ему не мешает.
Проверка синтаксиса в PowerShell 5.1:

```powershell
powershell -NoProfile -Command "$e=$null; [System.Management.Automation.Language.Parser]::ParseFile('tools\perf\Measure-Startup.ps1',[ref]$null,[ref]$e) | Out-Null; if($e){$e | ForEach-Object { $_.Message }} else {'OK'}"
```

## Что уже установлено на этой машине

- .NET SDK 11.0.101.
- `dotnet-counters` 8.0.547301 и `dotnet-trace` 8.0.547301 — установлены
  глобально. Проверка: `dotnet-counters --version`.
- WPR / `xperf.exe` / `tracerpt.exe` (Windows Performance Toolkit) — есть в
  Windows. ETW/WPR требуют запуска от администратора: в неэлевированной
  сессии недоступны (`Trace-Startup.ps1` сам проверяет права и падает с
  сообщением о необходимости elevated-запуска).
- НЕ работают: `Get-Counter` (счетчики сломаны — ошибка `CounterApiError`),
  PerfView / ProcMon / WPA (не установлены). Вместо них — WPR + `tracerpt`.

## Скрипты

| Скрипт | Назначение |
|---|---|
| `Measure-Startup.ps1` | Теплый старт N раз: время до первого окна (`MainWindowHandle`), маркер в логе, пик памяти. Пишет CSV+JSON в `tools/perf/results`. |
| `Measure-Runtime.ps1` | Ресурсы процесса за время работы: CPU по ядрам/проценту одного ядра, пики RAM (WorkingSet/Private), потоки, дескрипторы, время до окна; опционально `dotnet-counters collect` (`System.Runtime`: GC, JIT). Выборка CSV + сводка JSON в `tools/perf/results`. |
| `Analyze-StartupLog.py` | Фазы старта из сессионного `ktools_*.log` (таблица: смещение от первого события и дельта от предыдущей фазы) + сводка `process.started/exit` по утилитам. |
| `Trace-Startup.ps1` | ETW-трейс старта (только от администратора): WPR → ETL → XML → сводка. |
| `Summarize-Etl.py` | Дерево запусков процессов, файловые события по процессам, топ файлов. |
| `Summarize-Smoke.py` | Сводка длительностей шагов смоука по JSON-отчётам `tools/smoke.py --report` (до/после): медиана/мин/макс и доля ok по шагам, CSV+JSON в `tools/perf/results`. |
| `Measure-Ui.py` | Микрозамеры живого интерфейса: N прогонов `KTools.App.exe --selftest-perf --selftest-out=<временный json>` и сводка медиан метрик (N, медиана/мин/макс, мс, деталь), CSV+JSON в `tools/perf/results`. |

## Сводка смоуков (`Summarize-Smoke.py`)

Агрегирует один или несколько JSON-отчётов `python tools/smoke.py --report smoke.json`
(смоук на живом приложении, замеры «до/после» оптимизаций). Печатает таблицу по
шагам в порядке первого появления: шаг, прогонов (N), медиана, мин, макс (мс) и
доля ok (`3/3`); внизу — число отчётов, итог Ok, медиана общей длительности и
число упавших шагов. Отчёт без `Steps` или с пустым списком не ломает сводку;
шаг, встретившийся не во всех отчётах, получает своё честное N; нечисловое
`DurationMs` считается нулём (как в `tools/smoke.py`).

```python
# Пара отчётов «до» и «после» (или один файл — тогда N=1):
python tools/perf/Summarize-Smoke.py before-1.json before-2.json after-1.json after-2.json --label after
# Маска раскрывается самим Python (кавычки против раскрытия оболочкой):
python tools/perf/Summarize-Smoke.py "tools/perf/results/smoke-*.json" --label before
```

Результат: `tools/perf/results/smoke-summary-<label или stamp>-<stamp>.csv`
(`Step,N,MedianMs,MinMs,MaxMs,OkCount`) и одноимённый `.json` (сводка, итоги,
список отчётов и метаданные). `--out DIR` меняет каталог сохранения.

## Замер ресурсов процесса (`Measure-Runtime.ps1`)

Снимает `Get-Process` с шагом `-SampleMs` (по умолчанию 200 мс) на протяжении жизни
процесса: `TotalProcessorTime`, `WorkingSet64`, `PrivateMemorySize64`,
`Threads.Count`, `HandleCount`; отдельно фиксирует пики и момент появления
`MainWindowHandle`. Перед стартом штатно закрывает предыдущий экземпляр
`KTools.App` (приложение односинглтонное). По завершении приложения или истечении
`-TimeoutSec` (по умолчанию 120 с) процесс закрывается: `CloseMainWindow`, при
отказе — `Stop-Process -Force`. `-ExePath` по умолчанию резолвится как в
`Measure-Startup.ps1` (Program Files или свежая Release-сборка из `bin`).

```powershell
# Штатный старт приложения: снять ресурсы, пока оно работает; закроется по -TimeoutSec:
powershell -ExecutionPolicy Bypass -File tools/perf/Measure-Runtime.ps1 -TimeoutSec 120
# Прогон с аргументами (строка аргументов передаётся целиком):
powershell -ExecutionPolicy Bypass -File tools/perf/Measure-Runtime.ps1 -Arguments "--selftest --selftest-out=C:\temp\r.json" -TimeoutSec 60
# Плюс сырые счетчики System.Runtime (GC, JIT, исключения) через dotnet-counters:
powershell -ExecutionPolicy Bypass -File tools/perf/Measure-Runtime.ps1 -CollectCounters -TimeoutSec 120
```

Результат в `-OutDir` (по умолчанию `tools/perf/results`):

- `runtime-<stamp>.csv` — выборка по сэмплам:
  `TimestampSec,CpuSeconds,WorkingSetMb,PrivateMb,Threads,Handles`
  (`TimestampSec` — секунды от старта процесса; PowerShell 5.1 пишет дробную часть
  через запятую, как и `Measure-Startup.ps1`).
- `runtime-<stamp>.json` — сводка (поля ниже).
- `runtime-<stamp>-counters.csv` — только при `-CollectCounters`: сырой CSV
  `dotnet-counters collect` по провайдеру `System.Runtime`, без разбора скриптом.
  `--duration` передаётся в формате TimeSpan (`hh:mm:ss`), потому что суффикс вида
  `120s` отвергается парсером `dotnet-counters`. Если `dotnet-counters` не найден,
  скрипт выводит предупреждение и пишет `CountersCsv: null`.

| Поле JSON | Что это |
|---|---|
| `Exe`, `Arguments`, `ProcessId` | что и с какими аргументами запускалось |
| `Samples` | число сэмплов в CSV выборки |
| `WallSeconds` | полное время жизни процесса (от старта до выхода) |
| `WindowSeconds` | секунды до появления `MainWindowHandle`; `null` — окно не появилось |
| `TotalCpuSeconds` | процессорное время процесса (все потоки) |
| `AvgCpuPercentOneCore` | средняя нагрузка в процентах одного ядра: `TotalCpuSeconds / WallSeconds * 100` |
| `PeakWorkingSetMb`, `PeakPrivateMb` | пики Working Set и Private Bytes, МБ |
| `PeakThreads`, `PeakHandles` | пики числа потоков и дескрипторов |
| `ExitCode` | код возврата процесса (`null`, если прочитать не удалось) |
| `TimedOut` | `true` — процесс не завершился за `TimeoutSec` и был закрыт скриптом |
| `CountersCsv` | путь к CSV `dotnet-counters` или `null` (не передан `-CollectCounters`, `dotnet-counters` не найден, файл не создан) |

## Микрозамеры интерфейса (`Measure-Ui.py`)

Запускает живое приложение с `--selftest-perf` (режим из
`KTools.App/SelfTest/SelfTestRunner.Perf.cs`: навигация по 9 тегам,
сборка вкладки настроек по всем 18 скриптам, переключение флажка, загрузка
предпросмотра субтитров, разбор времени, постановка 200 файлов в очередь)
N раз подряд и сводит медианы метрик для сравнения «до/после». Перед каждым
прогоном закрывает уже запущенный `KTools.App` (приложение односинглтонное):
сначала мягко через `CloseMainWindow` главного окна, через 15 с — `taskkill /F`.
`--exe` по умолчанию ищется как в `Measure-Startup.ps1`: установленная копия
в Program Files, иначе свежая Release-сборка в `KTools.App/bin` (публикация
в приоритете, среди равных — свежая по времени изменения). `--runs` — 3,
`--timeout` на один прогон — 180 с.

```bash
python tools/perf/Measure-Ui.py
python tools/perf/Measure-Ui.py --runs 5 --timeout 240
python tools/perf/Measure-Ui.py --exe KTools.App/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/KTools.App.exe
```

Отчёт перф-режима: `{"Ok": bool, "DurationMs": number, "Metrics":
[{"Name": str, "Ms": number, "Runs": int, "Detail": str}]}`. Сводка по `Name`
в порядке первого появления: прогонов (в скольких прогонах метрика
встретилась), медиана, мин, макс (мс) и деталь из последнего прогона.
Записи `error.*` (упавший сценарий; отчёт при этом `Ok=true`) в медианы не
входят и печатаются отдельным списком «ОШИБКИ СЦЕНАРИЕВ». Сбой прогона (нет
файла отчёта, `Ok=false`, таймаут) скрипт не роняет: прогон попадает в
«СБОЙНЫЕ ПРОГОНЫ» с причиной (для `Ok=false` — первая запись `error.*`), его
метрики в медианы не идут, временный отчёт такого прогона остаётся на диске
(путь печатается в скобках), а код возврата становится 1. Не найден `--exe`
или сборка — тоже код 1.

Результат в `--out` (по умолчанию `tools/perf/results`):
`ui-summary-<stamp>.csv` (`Metric,N,MedianMs,MinMs,MaxMs,Detail`) и
одноимённый `.json` (`Metadata`, `Summary`, `Totals`, `ScenarioErrors`,
`RunList`).

## Стандартный протокол блока (до и после правки, одинаковые условия)

1. `powershell -ExecutionPolicy Bypass -File tools/perf/Measure-Startup.ps1 -Runs 5`
   записать медиану до окна. Холодный старт «как после перезагрузки» недоступен
   (машину не перезагружаем) — сравниваем теплые старты и считаем IO.
2. `python tools/perf/Analyze-StartupLog.py <свежий ktools_*.log>` — фазы и число
   запусков процессов.
3. От администратора: `Trace-Startup.ps1` — истина по файловым операциям.
4. `dotnet test KTools.slnx -c Debug -p:Platform=x64` с trx — соседние тесты не
   деградировали по времени.
5. Итоговые таблицы и отчёты — в GitHub issue #169; файлы замеров — в `tools/perf/results`.

## Важно для замеров на Release-сборке

Приложение предупреждает модальным диалогом «Запущена не основная копия», если
Release-сборка запущена не из папки зарегистрированной установки и её версия не
новее установленной (диалог появляется через 3 с после старта). В смоуке этот
диалог перехватывает единственный открытый ContentDialog и валит шаг
`windows-dialogs`. Для замеров и смоук-прогонов Release-сборку из другого
каталога собирайте с версией выше установленной, например:
`dotnet publish KTools.App/KTools.App.csproj -c Release -p:Platform=x64 -p:Version=2.3.4 -p:InformationalVersion=2.3.4 -p:FileVersion=2.3.4.0 -p:AssemblyVersion=2.3.4.0 -o <каталог>`.
Debug-сборки проверку неосновной копии пропускают (`BuildInfo.IsDiagnosticBuild`).

## Контрольные ориентиры (замеры 21.12.2026, Release win-x64 R2R, 3–7 повторов)

| Метрика | Ориентир |
|---|---|
| Старт до окна (медиана, 7 запусков) | ≈0,67 с; маркер готовности — ≈0,52 с; пик WS — ≈180 МБ |
| `--selftest-perf`: `settings.toggle` (медиана 20 переключений) | ≤3 мс (было 8,4) |
| `--selftest-perf`: `subtitle.patterns.load` (2000 реплик × 3 паттерна) | ≤25 мс (было 50,5) |
| `--selftest-perf`: `settings.build` (медиана по 18 скриптам) | ≈20 мс |
| Смоук Release: `settings-roundtrip` (медиана 3 прогонов) | ≤12 с (было 26,9) |
| Смоук Release: общая длительность | ≈19 с (было 38,7) |

Превышение — повод перепроверить профилем (`dotnet-trace` + `Measure-Ui.py`),
а не автоматический провал: машина общая, тайминги плавают.

## Точечные рецепты

```powershell
# Живые счетчики GC/CPU/JIT процесса (узнать PID из Диспетчера):
dotnet-counters monitor -p <pid> System.Runtime Microsoft-AspNetCore-Server-Kestrel
# Короткий runtime-трейс с CPU-семплами:
dotnet-trace collect -p <pid> --duration 00:00:20 -o tools/perf/results/ui.nettrace
```

## Юнит-замеры

Хелпер `KTools.App.Tests/TestHelpers/PerfTiming.cs`: `Measure` / `MeasureAsync` /
`CompleteWithin` (мягкий порог-триггер, не бенчмарк). Бюджеты брать с запасом —
машина общая, тайминги плавают. Пример есть в комментариях хелпера.
