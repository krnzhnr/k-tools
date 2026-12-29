# KTools — разбор долгов по зонам

Срез: `develop` @ `a2c62ec` (28.12.2026). Составлено по архитектурному аудиту (два независимых разбора
KTools и L-MPV, цифры перепроверены командами на этом же срезе).

## Статус на 29.12.2026 (волна debt-2, субагенты на отдельных клонах, проверено лидом)

Влито в `develop` merge-коммитами и запушено (`origin/develop` @ f39a969); ветки `debt/*` после сверки удалению подлежат, клоны `F:/KTools-work/*` оставлены. Проверка на итоговом `develop`: build 0/0, тесты 2279 passed / 11 skipped / 0 failed, `tools/smoke.py` 19/19 (21,9 с). Конфликты B1×C1/C2 разрешены лидом вручную (B1 поверх C1/C2: UiEventGuard + конструкторные зависимости; в BitrateViewerWindow/WhatsNewDialog обёртка C1 переключена на поля B1; сторожу AsyncVoidGuardTests добавлено исключение для App.xaml.cs — OnLaunched целиком в try/catch).

| Пункт | Ветка / коммит | Что сделано | Проверка лида |
|---|---|---|---|
| C3 | `debt/c3` @ 782cba8 | `ProcessRunnerBase` — единый путь исполнения; Abstract/Direct наследуют, контракты сохранены | build 0/0, тесты (этап) 2276/11/0 |
| B2 | `debt/b2` @ 491160b | `ScriptCatalog.ScriptTypes` — единый источник; регистрация и реестр из DI; `ScriptCount` вычисляется | build 0/0 |
| C2 | `debt/c2` @ 44f65f0 | старт без блокировок (InitializeAsync в конструкторе → await в OnLaunched; редирект активации через DispatcherQueue loop); писатели журнала — с комментариями «почему так» | build 0/0 |
| C1 | `debt/c1` @ dc11254 | `UiEventGuard.Run` — единственный async void в прод-коде; 27 обработчиков переведены; `AsyncVoidGuardTests` | build 0/0 |
| B1 | `debt/b1` @ 1b3ef11 | service locator убран: зависимости конструктором/`UiPageContext`, `App.Services` только в точке композиции; `ServiceLocatorGuardTests` усилен | build 0/0, тесты 2279/11/0, smoke 19/19 |

Осталось из долгов без согласования: нет (B1, B2, C1, C2, C3 закрыты). Пункты с пометкой «решение владельца» (A1, A2, A3, D2, E1, G1, G2) — по согласованию. Новый долг с F1 (чистый профиль, лишний x264_preset) — в силе.

---

## Статус на 28.12.2026 (волна debt-1, fast-субагенты, проверено лидом)

Влито в `develop` merge-коммитами и запушено (`origin/develop` @ 7e20665); ветки `debt/*` и
worktree `F:/KTools-work/debt-*` удалены. Проверка на итоговом `develop`: build 0/0,
тесты 2274 passed / 11 skipped / 0 failed, `tools/smoke.py` 19/19, sha256 пользовательского
settings.json не изменился. Сверх шести веток в `develop` добавлен один фикс (7e20665): окно
«Что нового» не автопоказывается в режиме `--selftest*` (после перевода версии на 2.3.4 из
CHANGELOG оно всплывало через 2.5 с и ломало шаг `windows-dialogs`).

| Пункт | Ветка / коммит | Что сделано | Проверка лида |
|---|---|---|---|
| E2 | `debt/e2` @ d351672 | `AllowUnsafeBlocks` убран из Core и App csproj | build 0/0, тесты 2271/14/0 |
| D3 | `debt/d3` @ 9224c84 | комментарий про SHA-пины приведён к реальности | YAML валиден |
| F3 | `debt/f3` @ 90a9e9d | новый `.github/workflows/build-test.yml` на PR | YAML валиден, шаги сверены с release |
| F2 | `debt/f2` @ ec8b7b6 | `KTOOLS_ALLOW_SECONDARY=1` обходит диалог неосновной копии; smoke.py ставит переменную | build 0/0, тесты 2271/14/0 |
| D1 | `debt/d1` @ 4a47356 | `Version` считается из заголовка CHANGELOG.md (Directory.Build.props); csproj без версии; README без версии; `manifest` 2.3.4.0; build_csharp fallback из CHANGELOG | msbuild: 2.3.4 / override 9.9.9; build 0/0, тесты 2271/14/0 |
| F1 | `debt/f1` @ 73fa91d | `--selftest*` пишет в `%TEMP%\KTools.SelfTest\<pid>`, копия реального settings.json только на чтение; + фикс дефолта `x265_deblock` ("0:0" → "0,0", не совпадал с опциями `0,0`) | build 0/0, тесты 2271/14/0, `tools/smoke.py` 19/19, sha256 реального settings.json не изменился |

Найдено при F1 (новый долг, сюда же): на **чистом** профиле (без пользовательского settings.json)
самотест падает на `settings-roundtrip`: после восстановления у «Кодирование видео» 69 записей
вместо 68 — лишний `x264_preset`, которого нет в дефолтах до переключения энкодера.
Ветка F1 от этого закрыта копией-снимком пользовательских настроек; сам дефект дефолтов не чинился.

Учтено: волны рефакторинга 1–4 (issue #169) уже прошли. Разрез Core/App сделан (`489d1a8`), крупные
менеджеры разложены на partial-файлы и вынесенные типы (`47ffd3d`), длинные методы скриптов/App/
ViewModel/CrashCoordinator/MediaProbeService разложены на шаги, `SelfTestRunner` разложен на
partial-по-шагам. Ниже — то, что волны **не закрыли**: остатки слоёв, DI, процессов, релизной
инженерии, изоляции зависимостей и самотестов.

## Как раздавать воркерам

- Один пункт = одна ветка/один PR. Не смешивать пункты.
- Перед работой прочитать `AGENTS.md` и `LOGGING.md` в корне дерева (нормативные документы
  проекта, коммитятся в репозиторий; этот файл — `TECH_DEBT.md`).
- Имплементеры работают по ponytail: минимальный полный дифф, без «заготовок на будущее».
- Сборка: `dotnet build KTools.slnx -c Release -p:Platform=x64` — должно быть 0 предупреждений
  (TreatWarningsAsErrors + AnalysisLevel latest-all).
- Тесты: `dotnet test KTools.App.Tests/KTools.App.Tests.csproj -c Release -p:Platform=x64` —
  0 падений (прогон ~2 200 тестов, часть `RequiresFfmpeg` даёт Inconclusive без бинарей — это норма).
- Живой смоук: `python tools/smoke.py` по Debug-сборке (19 шагов). Проверка поведения — только по
  смоуку и тестам, не «на глаз».
- Поведение и тексты журнала не менять. Если рефакторинг трогает методы с логами — сверять с `HEAD`
  мультимножество строковых литералов, пар `(EventId, LogStatus)` и счётчиков `Write(` — приём из #169.
- Пункты с пометкой **«решение владельца»** сначала согласовать, потом раздавать.

---

## A. Слои (Core ↔ App)

### A1. `KTools.Core` — Windows-таргет с именем UI-проекта · P2 · решение владельца
- `KTools.Core/KTools.Core.csproj:3` — `<TargetFramework>net10.0-windows10.0.26100.0</TargetFramework>`;
  `:4` — `<RootNamespace>KTools_App</RootNamespace>` (namespace до сих пор с именем UI-проекта).
- `using Windows.*` / `Microsoft.UI` в Core — 0 файлов; но есть `Microsoft.Win32.Registry`
  (`KTools.Core/Core/DependencyManager.Uninstall.cs:456`) и P/Invoke (kernel32/user32/rstrtmgr) —
  это не требует windows-таргета, но проверить на практике.
- Задача: пробный переезд `KTools.Core` на `net10.0` (или явное обоснование, почему нет).
  Переименование `RootNamespace` — отдельным пунктом: задевает все usings, риск конфликтов.
- Приёмка: `dotnet build` 0/0, `dotnet test` зелёные, `tools/smoke.py` 19/19.

### A2. UI-состояние живёт в Core · P1
- `KTools.Core/Core/AbstractScript.cs:320` — `ObservableCollection<FileQueueItem> FilesQueue`;
  `:328` — `SavedLogText`; `:413` — `IsProcessing`; `:418` — `StateChanged`.
- `KTools.Core/Core/FileQueueItem.cs:484-485` — ещё две `ObservableCollection<…>`.
- Это модель представления в слое логики: Core знает про обновление UI и коллекции для привязки.
- Задача: вынести отображуемое состояние в тип уровня App (например `ScriptRunState`/адаптер),
  оставив в Core чистые данные и события. `ObservableRangeCollection` — решить, где ей место.
- Приёмка: в `KTools.Core` не остаётся `ObservableCollection`/`INotifyPropertyChanged`/`EventHandler
  StateChanged`; тесты и смоук зелёные; поведение не меняется.

### A3. Три крупнейших файла — монолитом, без partial · P3 · решение владельца
- `KTools.App/UI/Controls/ScriptSettingsControl.xaml.cs` — 3 485 строк.
- `KTools.Core/Scripts/VideoEncodingScript.cs` — 3 138.
- `KTools.App/ViewModels/WorkPanelViewModel.cs` — 2 778.
- Всего 22 прод-файла > 1 000 строк, из них 10 > 1 500.
- В волне 2 на partial-файлы разложили `DependencyManager`, `LogService`, `SettingsManager`; эти три
  (и `FileListControl`, `TrackSelectionControl`, `WorkPanel.xaml.cs`) — не трогали: «классы-колоссы
  остались сознательно». Если решим разбивать — тем же способом (partial по обязанностям, без смены
  логики), отдельными PR на файл.
- Приёмка: файл < ~800 строк, тесты и смоук зелёные, сверка литералов с `HEAD` чистая.

---

## B. DI и состав приложения

### B1. Service locator в обход собственной декларации · P1
- `GetRequiredService` в прод-коде — 109 вызовов в 20 файлах, из них `App.Services.GetRequiredService` —
  64 в 18 файлах App (примеры: `KTools.App/MainPage.xaml.cs:43-45`, `:178`, `:503`;
  `KTools.App/UI/Pages/WorkPanel.xaml.cs`).
- `KTools.Core/Core/ScriptRegistry.cs:154-170` — 19 резолвов скриптов по `_serviceProvider`.
- `README.md:59` заявляет «DI-контейнер, внедрение через конструктор» — код этому не соответствует.
- Задача: страницы/контролы получают зависимости конструктором (через DI, фабрику страниц или
  явные параметры навигации); `App.Services` остаётся только в точке композиции (`App.xaml.cs`,
  `Program.cs`). Реестр скриптов перестраивается — см. B2.
- Приёмка: `grep -rn 'App\.Services\.GetRequiredService' KTools.App` пуст; `ScriptRegistry` не
  тянет 18 скриптов руками; тесты и смоук зелёные; README не врёт.

### B2. Новый скрипт = три ручные правки · P1
- `KTools.App/App.xaml.cs:840+` — 18 `services.AddTransient<Scripts.*>()`.
- `KTools.Core/Core/ScriptRegistry.cs:150-180` — ручной список из 18 `GetRequiredService`.
- `KTools.Core/Core/AppConstants.cs:151` — `ScriptCount = 18` дублирует число.
- Задача: единый список типов скриптов (или атрибут/`IEnumerable<AbstractScript>` из DI), из которого
  строится и регистрация, и реестр; `ScriptCount` либо выводится из реестра, либо проверяется тестом.
- Приёмка: три точки сведены к одной; тест «зарегистрировано == ScriptCount == фактическое число
  панелей»; добавление нового скрипта не требует ручных правок в трёх файлах.

---

## C. Процессы и асинхронность

### C1. 27 обработчиков `async void` · P2
- Все 27 — в `KTools.App` (`AudioTransplantControl.xaml.cs:104,114,124,155,164,173,252,358,491`;
  `FileListControl.xaml.cs:1133,1279`; `BitrateViewerWindow.xaml.cs:558` и т.д.).
- Исключение, вылетевшее из `async void`, роняет приложение (ловится только `CrashCoordinator`).
- Задача: единый безопасный паттерн для UI-событий (например, `SafeAsync`-обёртка с `try/catch` и
  записью в журнал) с сохранением поведения и текстов.
- Приёмка: необработанных `async void` без перехвата не остаётся; тесты/смоук зелёные.

### C2. Блокирующие ожидания в async-коде (sync-over-async) · P1
- `KTools.App/App.xaml.cs:162` — `_settingsManager.InitializeAsync().GetAwaiter().GetResult()` на старте.
- `KTools.App/Program.cs:200` — `RedirectActivationToAsync(...).AsTask().GetAwaiter().GetResult()`.
- `KTools.App/UI/Dialogs/WhatsNewDialog.cs:727` — `ready.Task.Result`.
- `KTools.Core/Services/Implementations/LogService.cs:696`,
  `LogService.Writer.cs:87`, `LogSubscriberHub.cs:324` — `.Result`/`.GetAwaiter().GetResult()`
  в фоновых циклах.
- Задача: разобрать каждый по одному — на UI-потоке (старт приложения, диалог) перевести на
  асинхронный путь; в фоновых писателях журнала оставить, но пометить комментарием «почему так».
- Приёмка: в `App.xaml.cs`/`Program.cs` нет блокирующих ожиданий в точках старта; смоук зелёный;
  старт не стал медленнее (`tools/perf/Measure-Startup.ps1`, ориентир 0,67 с).

### C3. Два раннера процессов дублируют логику · P2
- `KTools.Core/Infrastructure/AbstractProcessRunner.cs` — 707 строк; `DirectProcessRunner.cs` — 1 054
  строки (sealed, не наследует абстрактный). Оба: запуск, чтение stdout/stderr, таймаут, связанный
  CTS, регистрация в `ActiveProcessTracker`, `TerminateProcess` с ожиданием.
- Задача: свести к одному пути исполнения (общий базовый класс или композиция), сохранив различия в
  обвязке; поведение не менять.
- Приёмка: дублирующего кода запуска не остаётся; тесты `ProcessLayer`/Job Object зелёные.

---

## D. Версии, сборка, релиз

### D1. Версия приложения в пяти местах и расходится · P1
- `version.txt` — `2.2.0` (устарел);
- `KTools.App/KTools.App.csproj` — `2.3.1`;
- `CHANGELOG.md:1` — `# 2.3.4`;
- `README.md:15` — `(v2.3.1)`;
- `KTools_CSharp.iss:7` — `AppVersion=9.9.9-test`.
- Сейчас версию выставляет `build_csharp.py` (интерактивный `prompt_version_update`, `BUILD_VERSION`),
  а `KTOOLS.App`-версия и installer подтягиваются по-разному.
- Задача: один источник (например `Directory.Build.props` + `version.txt` как единственный файл) и
  так, чтобы версия в csproj/iss/README не разъезжалась; проверка в CI или в `build_csharp.py`.
- Приёмка: `grep` не находит версию в пяти разных значениях; сборка/упаковка работают как раньше.

### D2. Нет фиксации SDK и пакетов · P2 · решение владельца
- Нет `global.json`, нет `packages.lock.json`, нет `NuGet.config`. Стилевой пакет — предрелиз
  `StyleCop.Analyzers 1.2.0-beta.556` (`KTools.Core.csproj:19`, `KTools.App.csproj`).
- Задача: решить, фиксировать ли SDK (`global.json`) и транзитивные пакеты (`RestorePackagesWithLockFile`).

### D3. Комментарий про SHA-пины не соответствует workflow · P3
- `.github/workflows/upload-dependencies.yml:30-34` обещает «экшены закреплены по SHA (ишью 94)», а
  фактически: `actions/checkout@v7`, `actions/setup-dotnet@v6`, `actions/setup-python@v7`,
  `softprops/action-gh-release@v3`, плюс `anomalyco/opencode/github@latest` в пяти workflow.
- Политика владельца — плавающие теги без ручного ревью. Значит, чинить нужно комментарий/документ:
  убрать неверное обещание и записать выбор («плавающие теги — сознательно»).
- Приёмка: комментарий совпадает с реальностью; поведение CI не меняется.

---

## E. Зависимости и безопасность

### E1. Для ffmpeg/mkvtoolnix/eac3to/yt-dlp SHA не проверяется · P1 · решение владельца
- `KTools.Core/Core/DependencyManager.Install.cs:400` — событие `dependency.hash.skipped` при
  пропуске сверки; `KTools.Core/Core/DependencyRegistryCatalog.cs:16` — комментарий «пропуск намеренный».
- По SHA запинены только node и whisper; остальные тянются с мутабельного GitHub-релиза `deps-v1`.
- Задача: выкладывать манифест SHA-256 в самом релизе зависимостей (или перейти на неизменяемые теги
  `deps-vN` и проверять хэш), по образцу `animejanai-dependencies.json` + verify-скрипта из L-MPV.
  Меняет процесс выпуска зависимостей — сначала согласовать.
- Приёмка: `dependency.hash.skipped` не встречается в обычном сценарии установки (или остаётся только
  для явно «мутабельных» каналов вроде yt-dlp nightly, с обоснованием).

### E2. `AllowUnsafeBlocks` включён при нуле `unsafe` в коде · P3
- `KTools.Core/KTools.Core.csproj:10`, `KTools.App/KTools.App.csproj:28` — `true`, при этом
  `grep -rn '\bunsafe\b' KTools.App KTools.Core` даёт 0.
- Задача: убрать флаг из обоих проектов (если не нужен анализаторам/генераторам).
- Приёмка: сборка 0/0 без флага.

---

## F. Тесты и самотесты

### F1. `--selftest` пишет в реальный профиль пользователя · P1
- `KTools.App/SelfTest/SelfTestRunner.Settings.cs:150,168` — `settingsManager.SaveSettings()`.
  Файл — настоящий `%LocalAppData%\KTools\settings.json` (`KTools.Core/Services/Implementations/
  SettingsManager.cs:22`).
- Уже наступали: шаг шаблонов без ожидания готовности UI перезаписал `SearchTemplates`; поэтому перед
  прогоном снимают копию и сравнивают после.
- Задача: прогон самотеста в изолированном профиле (переменная окружения / `--selftest-profile=<dir>`,
  временный каталог данных), реальный пользовательский файл не трогать.
- Приёмка: sha256 реального `settings.json` до и после прогона совпадает; смоук 19/19.

### F2. Release-смоук из неосновной копии ломается о проверку основной · P1
- `KTools.App/App.xaml.cs:1794` — модальный диалог «Запущена не основная копия», перехватывает
  `ContentDialog` и валит шаг `windows-dialogs`; `BuildInfo.IsDiagnosticBuild` (`KTools.Core/Core/
  BuildInfo.cs:13`) скипает проверку только в Debug.
- Обход на замерах — собирать с `-p:Version` выше установленной (напр. `2.3.4`).
- Задача: явный флаг/переменная для смоука и perf-прогонов (например `--allow-secondary-instance`
  или env `KTOOLS_ALLOW_SECONDARY=1`), который проверка учитывает и оставляет запись в логе.
- Приёмка: Release-сборка из worktree с любой версией проходит `tools/smoke.py` 19/19.

### F3. На pull_request не запускаются сборка и тесты · P2
- `.github/workflows/csharp-release.yml` — только `push` в `develop`/теги `v*` и `workflow_dispatch`.
  PR запускает лишь `opencode-review.yml` (ревью, не сборка).
- Задача: workflow `build-test.yml` на `pull_request` (build + `dotnet test`), как в release-джобе
  (`csharp-release.yml:100`), без релиза/упаковки.
- Приёмка: PR получает обязательный чек build+test; на `develop` падение видно до мержа.

---

## G. Гигиена кода

### G1. 628 широких `catch (Exception)` · P3 · решение владельца
- `KTools.App` + `KTools.Core` — 628 совпадений, пустых catch нет, все пишут в журнал.
- Задача: ревизия по домам — оставить на границах (UI-обработчики, фоновые циклы, инфраструктура),
  в остальном сузить до конкретных типов; тексты и `EventId` не менять.

### G2. `WorkPanel.xaml.cs` — 1 672 строки code-behind · P3 · решение владельца
- layout, анимации, логика URL-панели, управление контролами рядом с `WorkPanelViewModel` — MVVM
  выдержан частично. Кандидат в отдельный пункт, только если решим трогать.

---

## Чего в аудите нет (и трогать не надо)

- **Наблюдаемость**: `LogService` (контракт `Write(eventId, level, status, properties)`), редакция
  путей, `CrashCoordinator` с бюджетами этапов, 22 файла тестов диагностики — сильнейшая сторона.
- **Job Objects / `ActiveProcessTracker`**: `KILL_ON_JOB_CLOSE`, проверка факта завершения после
  `TerminateProcess`, seam `IJobObjectApi` под тесты.
- **P/Invoke**: все 24 объявления помечены `[DefaultDllImportSearchPaths(System32)]`, подавление CA5392
  одно и с обоснованием.
- **Тесты**: 1 934 методов, chaos-набор (гонки, отмена, стресс), тест-страж `CoreLayerTests`,
  `RequiresFfmpeg → Inconclusive`.
- **Схема настроек** `SettingField` → автогенерация UI: параметр — это данные.

---

## Порядок раздачи (вечер)

| Шаг | Пункты | Почему сейчас | Размер |
|---|---|---|---|
| 1 | D1, F1, F2, E2 | независимы, маленькие, сразу снимают боль прогонов | S |
| 2 | B1, C2 | слои/DI и sync-over-async, задевают много файлов | M |
| 3 | B2, C3, C1 | реестр скриптов, раннеры, `async void` | M |
| 4 | A2, F3 | UI-состояние в Core, CI на PR | M |
| 5 | A1, A3, D2, E1, G1, G2 | повторное согласование с владельцем | L |

Итого: 8 пунктов P1 (A2, B1, B2, C2, D1, E1, F1, F2). Без согласования владельца сразу
раздаются шесть: D1, B1, B2, C2, F1, F2; E1 и A2 — сначала согласовать.
