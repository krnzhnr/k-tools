# Инструкции агентам и разработчикам (AGENTS.md)

KTools — настольное Windows-приложение (x64) для пакетной обработки медиафайлов: WinUI 3 поверх изолированных консольных утилит (`kt-ffmpeg/kt-ffprobe`, `mkvmerge/mkvpropedit`, `eac3to`, `qaac64`, `DEE`, `yt-dlp`). Очередь файлов → выбор скрипта → параметры → пакетная обработка с прогрессом, отменой и русскоязычным журналом.

**Этот файл — норма; [`LOGGING.md`](LOGGING.md) — обязательный детализированный регламент логирования (§6–7 ниже пересказывают только жёсткие запреты).** Если правило здесь и в коде расходятся — сначала код и тесты, потом правка этого файла, а не наоборот.

## 1. Стек и структура репозитория

- **Приложение** `KTools.App/` (WinUI 3, `Microsoft.WindowsAppSDK`, .NET 10, `net10.0-windows10.0.26100.0`):
  - `App.xaml.cs` — точка композиции: регистрация всех сервисов в DI (`ConfigureServices`), старт приложения.
  - `Program.cs` — точка входа/активации (одноэкземплярность, редирект активации).
  - `MainPage.xaml(.cs)`, `MainWindow.xaml(.cs)` — главная страница и окно.
  - `Scripts/` — скрипты обработки (18 штук, наследники `AbstractScript`).
  - `ViewModels/` — состояние UI (`CommunityToolkit.Mvvm`: `[ObservableProperty]`, `[RelayCommand]`).
  - `UI/Controls`, `UI/Pages`, `UI/Dialogs` — контролы, страницы, диалоги; `Services/` — сервисы уровня приложения; `SelfTest/` — шаги живого самотеста (см. §11).
- **Ядро** `KTools.Core/` (вся бизнес-логика, не зависит от WinUI):
  - `Core/` — `AbstractScript`, `ScriptRegistry`, `AppConstants`, `DependencyManager*` (partial), `FileQueueItem`, `ActiveProcessTracker`, пути/бинарники.
  - `Services/` (+ `Services/Implementations`) — `LogService` (partial), `SettingsManager` (partial), `MediaProbeService` и др.
  - `Infrastructure/` — раннеры процессов (`DirectProcessRunner`, `AbstractProcessRunner`), `ProcessExecutionContext`, `ProcessOutputBuffer`.
  - `Scripts/` — сами скрипты обработки и общие помощники скриптов; `Encoders/`, `Diagnostics/`, `Models/`.
- **Тесты** `KTools.App.Tests/` — MSTest + Moq + FluentAssertions (§10).
- **Решение и сборка**: `KTools.slnx`, `Directory.Build.props` (единый источник уровня анализаторов и версии — §9), `build_csharp.py` (релизный установщик Inno Setup → `setup_output/`), `KTools_CSharp.iss`, `tools/smoke.py` (живой смоук, §11), `tools/perf/` (замеры производительности).
- Прочее: `CHANGELOG.md` (§12), `README.md`, `TECH_DEBT.md` (разбор долгов и порядок раздачи), `IDEA.md` (обзор проекта для человека).

## 2. Слои и направление зависимостей

- **View (XAML)** → только отображение: стили, анимации, привязки, обработчики UI-событий. Code-behind минимален (интеграция с окном, навигация, дроп файлов). Логики скриптов в code-behind быть не должно.
- **ViewModel** — состояние UI и команды; наследование от `ObservableObject` или генераторы CommunityToolkit.
- **Services / Scripts / Infrastructure** — вся бизнес-логика, запуск утилит, работа с файлами и реестром. Сюда не должны протекать XAML-типы и элементы управления.
- Зависимости идут только вниз: App → Core. Core ничего не знает про App. После волны 1 рефакторинга (эпик #169) `KTools.Core` не должен содержать UI-состояния (`ObservableCollection`/`INotifyPropertyChanged` в моделях Core пока терпимы только как зафиксированный долг A2 в `TECH_DEBT.md` — новое такое состояние в Core не добавлять).
- SOLID: узкие интерфейсы (`ILogService`, `IPathManager`, `ISettingsManager`) вместо монолитных сервисов; зависимости только от абстракций; композиция вместо глубокой иерархии наследования; fail fast — проверка аргументов и файлов в начале метода.
- DRY/KISS/YAGNI/POLA: не плодить дубли логики и вёрстку; не писать абстракции «про запас»; метод делает ровно то, что обещает имя; Boy Scout — тронутый файл оставляем чище, чем был. **Ponytail**: минимальный полный дифф, сначала существующие паттерны проекта, stdlib/платформа раньше новых зависимостей, удаление лучше добавления, заготовок «на будущее» не писать.

## 3. DI и service locator — жёсткий запрет

1. **Зависимости — только конструктором.** Все сервисы, ViewModel и runner-ы регистрируются в `App.xaml.cs` (`ConfigureServices`) и внедряются через конструктор. Создавать сервисы «руками» (`new LogService(...)` вне DI и тестов) запрещено.
2. **`GetRequiredService` вне точки композиции запрещён.** `App.Services.GetRequiredService<T>()` допустим только в `App.xaml.cs` и `Program.cs` (сама точка композиции). Страницы, контролы, ViewModel и скрипты получают зависимости конструктором или явными параметрами навигации; резолв из `IServiceProvider` внутри бизнес-логики — нарушение. Финальная приёмка TECH_DEBT B1: `grep -rn 'App\.Services\.GetRequiredService' KTools.App` пуст, реестр скриптов строится из DI (не 19 ручных резолвов в `ScriptRegistry`). Сторожевой тест: `ServiceLocatorGuardTests`.
3. **Новый скрипт** — см. регламент в §4 (после B2 это одна точка; до неё — три).

## 4. Регистрация нового скрипта (`AbstractScript`)

После пункта B2 единый источник — статический список типов `ScriptCatalog.ScriptTypes` в `KTools.Core/Core/ScriptCatalog.cs` (порядок = порядок в реестре/навигации). Из него строятся и регистрация в DI (`App.xaml.cs`: цикл по каталогу, `AddTransient(typeof(AbstractScript), scriptType)`), и реестр (`ScriptRegistry` получает `IEnumerable<AbstractScript>` конструктором из DI); `AppConstants.ScriptCount` вычисляется из каталога и сверяется тестом `ScriptCatalogTests` (каталог без дублей покрывает всех конкретных наследников `AbstractScript` в Core). Добавление скрипта = одна правка в каталоге + сам класс скрипта.

## 5. Процессы и утилиты

- Все дочерние консольные процессы (ffmpeg, mkvmerge, qaac, eac3to, yt-dlp...) запускаются **только** через `DirectProcessRunner` с контекстом `ProcessExecutionContext` (подробности — `LOGGING.md` §6).
- Каждый процесс регистрируется в `ActiveProcessTracker` — гарантированное завершение при отмене и закрытии приложения; Job Objects (`KILL_ON_JOB_CLOSE`) — не отключать и не обходить.
- В лог пишется полная открытая строка запуска `CommandLine` со всеми флагами кодирования и маппингами (`process.started`).
- Вывод утилит собирается через `ProcessOutputBuffer` (кольцевой буфер, отсечение баннеров версий); результат — типизированный `ProcessResult` с верификацией артефакта (`OutputExists`).
- Бинарники берутся только из `bin/` приложения через `IPathManager` — изоляция от системного `PATH`; пути формируются через `Path.Combine`/`Path.GetFullPath`, аргументы CLI с путями заключаются в кавычки.

## 6. Логирование (краткая выжимка; полный регламент — LOGGING.md)

1. **Единственный способ** записи — `_logService.Write(eventId, level, status, message, exception, source, properties)`. Устаревшие `DebugLog`/`Info`/`Warn`/`Error`/`Fatal`/`Exception` запрещены (проверяет `StructuredLoggingQualityTests.ProductionCode_ContainsNoLegacyLogCalls`).
2. `EventId` — точечная латинская нотация в нижнем регистре (`^[a-z][a-z0-9]*([._-][a-z0-9][a-z0-9]*)+$`); для системных событий — константы `AppEventIds`, `ProcessEventIds`, `SettingsEventIds`, а не строковые литералы. `LogStatus` обязателен у каждого события.
3. `message` — **строго русский язык**. **Запрещено** встраивать `{ex.Message}` в текст сообщения: исключение передаётся только в параметр `exception` (проверяет `ProductionCode_LogMessages_DoNotEmbedExceptionMessages`).
4. Свойства — только через `LogProps.Create(...)` и только ключи из белого списка `LogRedactor.AllowedPropertyKeys`. Открытые пути пользователей в свойствах запрещены: пути — через `LogProps.FileName(...)`/`LogProps.RootName(...)`.
5. Значения настроек пишутся в журнал в открытом человекочитаемом виде через свойство `Value` (хэш — только опционально, не вместо значения).
6. Формат журнала на диске по умолчанию — построчный текст (`LogFileFormat.Text`, разделитель ` | `), чтение прозрачно поддерживает и JSON Lines. Неблокирующая запись идёт через `Channel<LogWorkItem>`; в UI-потоке логирование не должно блокироваться.

## 7. XAML и MVVM

1. **Только компилируемый `x:Bind`** с явным `Mode` (`OneWay`/`TwoWay`/`OneTime`). Рефлексивный `{Binding}` запрещён.
2. Пространства имён — только `Microsoft.UI.Xaml*`; устаревшие UWP-импорты `Windows.UI.Xaml` недопустимы.
3. Тяжёлые секции (большие диалоги, панели) — отложенная загрузка через `x:Load="{x:Bind ...}"`.
4. **Строгая иерархия `SettingsExpander`/`SettingsCard`**: прямыми детьми `<community:SettingsExpander.Items>` могут быть **только** `<community:SettingsCard>`. Любой другой элемент напрямую (`Border`, `Grid`, `StackPanel`, `Button`...) вызывает фатальный `COMException` при разворачивании. Произвольная вёрстка — только внутри `Content` у `SettingsCard`.
5. Кастомному контенту карточки обязательны `ContentAlignment="Vertical"` и `HorizontalContentAlignment="Stretch"`, иначе контент сжимается в правую колонку.
6. Доступность: у каждого интерактивного элемента с иконкой — `AutomationProperties.Name` или `ToolTipService.ToolTip`.
7. Сброс фокуса с текстовых полей (`TextBox`, `NumberBox`) при Enter/клике по свободной области — через глобальный `FocusHelper` на `MainPage`.

## 8. Асинхронность и производительность UI

1. **Запрещено блокировать UI-поток**: `.Result`, `.Wait()`, `.GetAwaiter().GetResult()`, `Thread.Sleep()` в коде, который может выполняться на UI-потоке. Фон — `async/await` + `Task.Run()`, долгие операции пробрасывают `CancellationToken`.
2. **`async void` — только для UI-событий** и только с перехватом исключений в журнал через единую обёртку `UiEventGuard.Run` (единственный санкционированный `async void` в прод-коде; сторожевой тест `AsyncVoidGuardTests`). Исключение — точка жизненного цикла `App.OnLaunched`, где тело целиком в try/catch с записью исключения в журнал. В не-UI коде `async void` запрещён.
3. Большие списки (файлы, логи, дорожки) — виртуализированные `ListView`/`ItemsRepeater` с `ItemsStackPanel`; сотни динамических элементов в `StackPanel` внутри `ScrollViewer` запрещены.
4. Главное окно: базовая ширина 800 DIP, высота 740 DIP (минимум 620); ограничение высоты через `WM_GETMINMAXINFO` (`DisplayArea.WorkArea.Height - 40`) — обязательно для ноутбуков с масштабом 125%+.

## 9. Сборка, анализаторы, версия

1. **Строгий статический анализ по умолчанию**: `AnalysisLevel=latest-all`, `WarningLevel=9999`, `TreatWarningsAsErrors=true`, `CodeAnalysisTreatWarningsAsErrors=true`. Эти свойства живут **только** в корневом `Directory.Build.props` — в csproj их не дублировать (csproj импортируется позже и молча перебивает общий файл, проект остаётся в мягком режиме).
2. Исключения — только в корневом `.editorconfig`, каждое с комментарием-причиной (допустимые причины перечислены в RULES/`.editorconfig`). Правило без причины не отключается никогда. Локально — `[SuppressMessage(..., Justification=...)]` или точечный `#pragma warning disable` с объяснением, почему правило здесь не работает.
3. «Карантин» `severity = suggestion` — для верных правил с большим объёмом правок; выводится из карантина отдельной задачей. Тестовый проект — вне `latest-all` (`AnalysisLevel=latest-recommended`).
4. **Проверка перед пушем:** `dotnet build KTools.slnx -c Debug -p:Platform=x64` — 0 предупреждений, и `dotnet test KTools.slnx -c Debug -p:Platform=x64` — 0 падений (часть тестов `RequiresFfmpeg` даёт `Inconclusive` без бинарей — это норма). Красная сборка из-за анализатора нормальна; отключить правило без причины — нет.
5. **Версия приложения — из заголовка `CHANGELOG.md`** (единственный источник, `Directory.Build.props`); в csproj/iss/README версию не дублировать (пункт D1 `TECH_DEBT.md`, закрыт).
6. Сборка/тесты в CI — на push в `develop`, теги `v*` и на pull request (`.github/workflows/build-test.yml`, `csharp-release.yml`). Релиз — мерж `develop → main` (no-ff) + тег `vX.Y.Z`, дальше CI собирает сам.

## 10. Тесты

1. Именование: `MethodName_StateUnderTest_ExpectedBehavior` (например `ProbeAsync_ValidMkvFile_ReturnsTrackStructure`).
2. Тесты с файлами на диске используют уникальную папку `Path.GetTempPath()` и удаляют её в `[TestCleanup]`.
3. Внешние службы (`ILogService`, `IPathManager`, `ISettingsManager`) мокаются через Moq; утверждения — FluentAssertions.
4. Сторожевые (guard) тесты фиксят архитектурные запреты этого файла: сервис-локатор, легаси-вызовы лога, интерполяцию `{ex.Message}` в сообщения, слой Core (`CoreLayerTests`). Новый запрет — новый guard-тест, а не устное соглашение.
5. Тесты, требующие STA-хоста (окна, страницы, дроп, `DispatcherQueue`, Win2D), помечены `[Ignore]` и не проверяются юнит-тестами — их покрывает смоук (§11).

## 11. Живой смоук и самотест

1. `python tools/smoke.py` собирает Debug-инсталляцию и прогоняет шаги `--selftest` реального приложения (19 шагов: табы, дроп, диалоги, roundtrip-долг и т.д.), код возврата 0/1. Юнит-тесты не заменяют смоук для UI-жизни.
2. Правка в `Dispose`, жизненном цикле страниц, `CollectionChanged`, `DispatcherQueue`, статическом состоянии или P/Invoke сопровождается либо новым шагом смоука, либо регрессионным юнит-тестом. «Проверил руками» — не проверка.
3. Точки расширения: `KTools.App/SelfTest/SelfTestRunner.cs` (шаги и отчёт), `WorkPanel.TryAddFilesForSelfTest` / `IsFileListReadyForSelfTest` (доступ к живому UI). Смоук-хуки — только `internal`, в публичный API не выходят.
4. `--selftest*` **не пишет в реальный профиль**: запись идёт во временный каталог (`%TEMP%\KTools.SelfTest\<pid>`), реальный `%LocalAppData%\KTools\settings.json` трогается только на чтение (пункт F1 `TECH_DEBT.md`, закрыт; sha256 до/после должен совпадать).
5. Смоук/замеры из неосновной копии: переменная `KTOOLS_ALLOW_SECONDARY=1` обходит диалог «Запущена не основная копия» (пункт F2, закрыт); `tools/smoke.py` ставит её сам. Release-замеры вне основной установки `F:\Programs\KTools` дополнительно требуют `-p:Version` выше установленной.
6. Окно «Что нового» в режиме `--selftest*` автопоказ не делает.

## 12. CHANGELOG.md

1. Формат записи краткий: мини-заголовок, двоеточие, краткое описание бизнес-логики — без имён классов, путей файлов и технических подробностей.
2. Имена сущностей интерфейса — обычные («кнопка закрепления»), без уменьшительных и жаргонизмов.
3. Заголовок версии — чистый `# X.Y.Z`, без пометок в скобках («(не выпущено)»). Верхний блок — версия в работе; выпущенный блок не трогаем, новые записи идут в него сверху в новый блок.
4. Разделы блока: `### Главное`, `### Изменено`, `### Исправлено` (пустые не выводятся). Перед нумерованным списком — пустая строка.

## 13. Установщик и релизная инженерия

1. Inno Setup в `KTools_CSharp.iss` — per-user: ярлыки только через `{autodesktop}` (не `{commondesktop}`, иначе `0x80070005` без администратора).
2. Ярлык на рабочем столе выключен по умолчанию: в задаче `desktopicon` — только `unchecked`, `checkedonce` запрещён; создание при обновлении — по фактическому наличию ярлыка (`ShouldCreateDesktopIcon`), тихое обновление через `UpdateService` запускается с `/MERGETASKS="!desktopicon"`.
3. Пути и файлы для утилит/субтитров: `Path.Combine`/`Path.GetFullPath`, аргументы с путями — в кавычках; субтитры и логи читаются/пишутся с поддержкой `CodePagesEncodingProvider` (Windows-1251, UTF-8 с BOM/без BOM).

## 14. Порядок работы и раздачи задач

- Один пункт `TECH_DEBT.md` = одна ветка/один PR (`debt/<id>` от `develop`), пункты не смешивать. Ветки и worktree после мержа удалять.
- Пункты с пометкой «решение владельца» (A1, A3, D2, E1, G1, G2) сначала согласовываются с владельцем, потом раздаются. Без согласования сразу идут: B1, B2, C1, C2, C3 (волна debt-2); A2 — P1, но «сначала согласовать» (см. `TECH_DEBT.md`).
- Поведение и тексты журнала не менять без задачи на то. Рефакторинг методов с логами — сверять с `HEAD`: мультимножество строковых литералов, пар `(EventId, LogStatus)` и счётчиков `Write(`.
- Ponytail: минимальный полный дифф, без «заготовок на будущее»; каждый пункт — отдельный коммит(ы) с проверенной сборкой и тестами.
- ISSUE-закрытие вручную комментарием с `file:line` (`Closes #N` не срабатывает: правки в `develop`, `main` — релизы).
- Этот файл (`AGENTS.md`), `LOGGING.md` и `TECH_DEBT.md` **коммитятся в репозиторий** — правила должны быть видны любому клону и субагенту. `.gitignore` не должен их скрывать.
