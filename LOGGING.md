# Руководство по структурированному логированию и инфраструктуре процессов в K-Tools

Данный документ является официальным практическим руководством и архитектурным стандартом по использованию слоя структурированного логирования, безопасной обработки диагностических данных и управления внешними процессами в проекте K-Tools.

---

## 1. Архитектурные принципы нового слоя логирования

Новый слой логирования K-Tools решает задачи высокой производительности, надёжности, приватности пользовательских данных и глубокой наблюдаемости поведения приложения:

1. **Неблокирующая пакетная обработка**:
   - Логирование выполняется через высокопроизводительный асинхронный канал `System.Threading.Channels.Channel<LogWorkItem>`.
   - Вызовы `_logService.Write` мгновенно возвращают управление и не блокируют UI-поток.
   - Фоновый поток `_writerTask` производит пакетную запись (`LineBatchBytes = 128 КБ`) в журнал с использованием буферизованной записи строк и пулов буферов `System.Buffers`.

2. **Человекочитаемый построчный текстовый формат по умолчанию (`LogFileFormat.Text`)**:
   - Журнал на диске по умолчанию формируется в классическом текстовом виде с удобными разделителями ` | ` (`Время | УРОВЕНЬ | Источник | № | EventId | Статус | Сообщение | Контекст | props{...}`).
   - Лог легко открывается и анализируется человеком в Блокноте без парсеров JSON.
   - При необходимости доступен формат JSON Lines (`LogFileFormat.Jsonl`). Чтение журнала (`ReadCurrentLog`, `ReadRecentEvents`) прозрачно поддерживает оба формата.

3. **Защита конфиденциальных данных и приватность (`LogRedactor`)**:
   - Все события перед записью проходят автоматическое маскирование: пароли, токены авторизации, API-ключи и персональные пути автоматически заменяются на маркер `[redacted]`, а пути файлов сводятся к именам.
   - В лог разрешено передавать только разрешённый список свойств (`AllowedPropertyKeys`). Любые неавторизованные свойства отсеиваются.

4. **Аварийная устойчивость (`EmergencyLogSink`)**:
   - При фатальных сбоях, необработанных исключениях в доменах приложения (`AppDomain.UnhandledException`) или отказе основной очереди запись осуществляется напрямую на диск через синхронный аварийный приёмник `EmergencyLogSink.Shared`.

5. **Абсолютная русскоязычная локализация**:
   - Все диагностические сообщения, описания шагов, контекст в блоках `catch` пишутся исключительно на русском языке с исчерпывающей информативностью.

---

## 2. Основной API: Сервис логирования `ILogService`

### 2.1. Запрет устаревших методов
Категорически **запрещены** устаревшие неструктурированные методы:
* `_logService.DebugLog(...)`
* `_logService.Info(...)`
* `_logService.Warn(...)`
* `_logService.Error(...)`
* `_logService.Fatal(...)`
* `_logService.Exception(...)`

Нарушение этого правила проверяется статическим интеграционным тестом `StructuredLoggingQualityTests.ProductionCode_ContainsNoLegacyLogCalls`.

---

### 2.2. Метод `ILogService.Write`
Единственным стандартным способом записи событий является метод `Write`:

```csharp
void Write(
    string eventId,
    LogLevel level,
    LogStatus status,
    string message,
    Exception? exception = null,
    string? source = null,
    IReadOnlyDictionary<string, object?>? properties = null);
```

> Примечание (ишью 128): в `ILogService` сохранена вторая перегрузка
> `Write(LogEvent)` — это транспортная воронка, а не второй способ записи.
> Каноническая перегрузка выше строит событие и делегирует ему же;
> напрямую `Write(LogEvent)` пользуются только исполнители процессов и очереди
> (`AbstractProcessRunner`, `DirectProcessRunner`, `QaacRunner`, `WorkPanelViewModel`), которым нужны
> типизированные поля (`OperationId`, `ItemId`, `ProcessId`, `Pid`, `Attempt`,
> `Tool`, `ExitCode`, `DurationMs`). Устаревших методов `DebugLog`/`Info`/`Warn`/
> `Error`/`Fatal`/`Exception` в контракте нет, их отсутствие проверяет тест
> `StructuredLoggingQualityTests.ProductionCode_ContainsNoLegacyLogCalls`.

#### Параметры:
* **`eventId`** (*string*, обязательный): Машиночитаемый точечный идентификатор события латиницей в нижнем регистре (например, `settings.changed`, `process.started`, `ui.files.dropped`).
* **`level`** (*LogLevel*, обязательный): Уровень важности: `Debug`, `Info`, `Warning`, `Error`, `Fatal`.
* **`status`** (*LogStatus*, обязательный): Семантический статус состояния операции:
  - `Running` — процесс или операция выполняется прямо сейчас.
  - `Succeeded` — операция полностью успешно завершена.
  - `PartiallySucceeded` — операция завершена успешно, но были некритичные предупреждения.
  - `Failed` — произошёл сбой или ошибка.
  - `Cancelled` — операция отменена пользователем или тайм-аутом.
  - `Skipped` — операция пропущена (например, файл уже обработан или не поддерживается).
  - `Changed` — зафиксировано изменение состояния данных или настроек.
* **`message`** (*string*, обязательный): Человекочитаемое описание на русском языке без технического мусора.
* **`exception`** (*Exception?*, опциональный): Объект перехваченного исключения.
* **`source`** (*string?*, опциональный): Имя компонента-источника (`nameof(MyClass)`).
* **`properties`** (*IReadOnlyDictionary<string, object?>?*, опциональный): Структурированные параметры события, формируемые через `LogProps`.

---

## 3. Правила формирования `EventId`

1. **Формат**: Только строчные латинские буквы, цифры, точки, дефисы или подчёркивания. Должен удовлетворять регулярному выражению:
   ```regex
   ^[a-z][a-z0-9]*([._-][a-z0-9][a-z0-9]*)+$
   ```
2. **Иерархия областей**:
   - `app.*` — уровень приложения и жизненного цикла (`app.started`, `app.shutdown.completed`).
   - `settings.*` — уровень конфигурации и сохранения настроек (`settings.changed`, `settings.load.completed`).
   - `process.*` — запуск и завершение внешних утилит (`process.started`, `process.exit`, `process.cancelled`).
   - `script.*` — бизнес-логика скриптов обработки (`script.rename.applied`, `script.batch.started`).
   - `ui.*` — взаимодействие пользователя с графическим интерфейсом (`ui.files.dropped`, `ui.tab.switched`).
3. **Централизация**:
   - При логировании общесистемных событий используйте типизированные константы из `AppEventIds`, `ProcessEventIds` и `SettingsEventIds` вместо строковых литералов.

---

## 4. Безопасная передача свойств через `LogProps`

Для предотвращения утечки абсолютных путей к файлам пользователей и закрытых данных используйте вспомогательный класс `LogProps`.

### 4.1. Разрешённые ключи (`Allowlist`)
Запрещено передавать произвольные ключи свойств. Разрешены только ключи из `LogRedactor.AllowedPropertyKeys`:
- `FileName`, `OutputName`, `InputName`, `Extension`
- `ErrorCode`, `Count`, `Total`, `Index`, `DurationMs`, `ElapsedMs`
- `Tool`, `ToolVersion`, `ExitCode`, `Pid`, `ProcessId`, `OperationId`, `ItemId`
- `CommandLine` (полная строка запуска процесса с аргументами и флагами)
- `Key`, `Value` (имя и сохраняемое значение параметра настроек)
- `Persisted`, `Changed`, `Status`, `Stage`, `Page`, `Control`

### 4.2. Маскирование путей и токенов
* **Имя файла**:
  ```csharp
  // НЕЛЬЗЯ: properties: LogProps.Create("Path", fullPath) — "Path" не в allowlist, а fullPath раскрывает имя пользователя!
  // ПРАВИЛЬНО:
  properties: LogProps.Create("FileName", LogProps.FileName(fullFilePath))
  ```
* **Корневой каталог**:
  ```csharp
  properties: LogProps.Create("FileName", LogProps.RootName(fullFolderPath))
  ```
* **Хэш чувствительной строки**:
  ```csharp
  properties: LogProps.Create("Fingerprint", LogProps.Fingerprint(sensitiveValue))
  ```

---

## 5. Обработка исключений и логирование в блоках `catch`

### 5.1. Главное правило: запрет интерполяции исключений в `message`
Текст исключения `ex.Message` передаётся **исключительно** через параметр `exception`. Запрещено встраивать `{ex.Message}` в текст сообщения!

```csharp
// КАТЕГОРИЧЕСКИ ЗАПРЕЩЕНО:
catch (Exception ex)
{
    _logService.Write(
        "operation.failed",
        LogLevel.Error,
        LogStatus.Failed,
        $"Ошибка при обработке файла: {ex.Message}", // ОШИБКА: нарушает тест ProductionCode_LogMessages_DoNotEmbedExceptionMessages
        ex);
}

// ПРАВИЛЬНО:
catch (Exception ex)
{
    _logService.Write(
        "operation.failed",
        LogLevel.Error,
        LogStatus.Failed,
        "Не удалось выполнить обработку входного медиафайла",
        ex,
        source: nameof(MediaService),
        properties: LogProps
            .Create("ErrorCode", "MEDIA_PROCESSING_FAILED")
            .With("FileName", LogProps.FileName(inputPath)));
}
```

---

## 6. Запуск внешних процессов: `DirectProcessRunner` и `ProcessExecutionContext`

Все вызовы консольных утилит (FFmpeg, mkvmerge, QAAC, eac3to, Whisper) должны выполняться через современный слой управления процессами.

### 6.1. Создание контекста выполнения
```csharp
var context = ProcessExecutionContext.Create(
    tool: "ffmpeg",
    operationId: batchContext.OperationId,
    itemId: fileItem.Id,
    expectedArtifact: outputFilePath);
```

### 6.2. Запуск через `DirectProcessRunner`
```csharp
var runner = new DirectProcessRunner(_logService);

ProcessResult result = await runner.RunAsync(
    binaryPath: ffmpegPath,
    tool: "ffmpeg",
    arguments: cliArguments,
    context: context,
    onOutputLine: line => ParseProgress(line),
    onErrorLine: line => ParseErrors(line),
    isCancellationRequested: () => _isCancelled,
    cancellationToken: cancellationToken,
    expectedArtifact: outputFilePath);

if (result.IsSuccess)
{
    // Успешное выполнение, результат подтверждён наличием файла на диске
}
else if (result.IsCancelled)
{
    // Процесс корректно остановлен и очищен
}
else
{
    // Ошибка: result.ErrorCode, result.OutputTail содержат безопасный контекст ошибки
}
```

### 6.3. Преимущества `DirectProcessRunner`:
1. Автоматическая регистрация в `ActiveProcessTracker` и гарантированное завершение при закрытии приложения.
2. Автоматическое логирование старта (`process.started`) с открытой строкой вызова `CommandLine`, кода завершения (`process.exit`) и времени работы (`DurationMs`).
3. Кольцевой буфер хвоста вывода `ProcessOutputBuffer` с отсечением баннеров версий ffmpeg.
4. Верификация создания выходного артефакта (`OutputExists`).

---

## 7. Логирование настроек и `PersistenceResult`

При работе с `ISettingsManager` сохранение настроек возвращает объект `PersistenceResult`.

1. **Неизменённые параметры (`PersistenceResult.Unchanged`)**:
   - Если пользователь выбрал значение, которое уже сохранено, метод возвращает `PersistenceResult.Unchanged(group, key)` со статусом `Succeeded` и кодом `NONE`.
   - В UI-моделях (`ScriptSettingsViewModel`) такое состояние обязано переводиться в `SettingCommitState.None` и не генерировать ложных предупреждений в журнале:
   ```csharp
   if (result.IsSuccess && !result.Persisted)
   {
       // Значение не изменилось: лог warning не пишется, состояние None
       state = SettingCommitState.None;
       return;
   }
   ```
2. **Человекочитаемые значения параметров**:
   - В журнал записывается понятное описание и реальное сохраняемое значение параметра через свойство `Value`:
   ```csharp
   _logService.Write(
       "settings.script_parameter.committed",
       LogLevel.Info,
       LogStatus.Changed,
       $"Параметр '{key}' сохранён в настройках: '{displayValue}'",
       source: LogSource,
       properties: LogProps.Create("Key", key).With("Value", displayValue));
   ```
   - Хэш значения (`ValueHash`) сохраняется опционально для обратной совместимости, но не заменяет собой человекочитаемые данные.

---

## 8. Чек-лист проверки перед коммитом изменений

Перед отправкой любого PR или коммита проверьте:
- [ ] Все вызовы логирования используют только метод `_logService.Write(...)`.
- [ ] Идентификатор `EventId` записан точечной латинской нотацией в нижнем регистре.
- [ ] Текст сообщения `message` написан на русском языке и не содержит интерполяций `{ex.Message}`.
- [ ] Свойства передаются через `LogProps.Create(...)` и содержат только имена из `AllowedPropertyKeys`.
- [ ] Пути к файлам очищены через `LogProps.FileName(...)` или `LogProps.RootName(...)`.
- [ ] В блоках `catch` передаётся экземпляр исключения и код ошибки `ErrorCode`.
- [ ] Все юнит-тесты успешно проходят: `dotnet test KTools.sln -c Debug -p:Platform=x64`.
