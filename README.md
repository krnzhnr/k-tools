<p align="center">
  <img src="assets-icon.png" width="128" height="128" alt="KTools icon" />
</p>

<p align="center">
  <a href="https://github.com/krnzhnr/k-tools/releases/latest"><img src="https://img.shields.io/github/v/release/krnzhnr/k-tools?label=%D1%80%D0%B5%D0%BB%D0%B8%D0%B7" alt="Последний релиз" /></a>
  <a href="https://github.com/krnzhnr/k-tools/releases"><img src="https://img.shields.io/github/downloads/krnzhnr/k-tools/total?label=%D1%81%D0%BA%D0%B0%D1%87%D0%B8%D0%B2%D0%B0%D0%BD%D0%B8%D1%8F" alt="Скачивания" /></a>
  <a href="https://github.com/krnzhnr/k-tools/actions/workflows/csharp-release.yml"><img src="https://github.com/krnzhnr/k-tools/actions/workflows/csharp-release.yml/badge.svg" alt="Сборка" /></a>
  <img src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet" alt=".NET 10" />
  <a href="LICENSE"><img src="https://img.shields.io/github/license/krnzhnr/k-tools?label=%D0%BB%D0%B8%D1%86%D0%B5%D0%BD%D0%B7%D0%B8%D1%8F" alt="Лицензия MIT" /></a>
</p>

# KTools

KTools (v2.3.1) — настольное приложение для Windows, предназначенное для пакетной обработки медиафайлов: перекодирования, ремуксинга, редактирования дорожек и метаданных. Реализовано на C# (.NET 10, WinUI 3).

Файлы добавляются в очередь, после чего выбирается скрипт обработки с настраиваемыми параметрами. Приложение ведёт прогресс выполнения, поддерживает отмену операций и подробное журналирование.

Внешние утилиты (`kt-ffmpeg`, `kt-ffprobe`, `mkvmerge`, `eac3to`, `qaac64`, `yt-dlp`, `DEE`) поставляются в каталоге `bin/` и по умолчанию изолированы от системного `PATH`. При необходимости можно указать собственный исполняемый файл либо разрешить поиск в `PATH` (раздел «Компоненты»).

---

## Возможности

### Видео и контейнеры

- **Кодирование видео** — NVENC (H.264/HEVC/AV1) и CPU-кодеки (x264/x265), вшивание субтитров (хардсаб).
- **Конвертация контейнеров** — MKV ↔ MP4 без перекодирования.
- **Очистка метаданных** — удаление глобальных тегов и служебных заголовков.
- **Разборка контейнера** — массовое извлечение потоков с категоризацией и автоматическим именованием.

### Аудио

- **Кодирование** — 15+ форматов (QAAC, FLAC, AC3/EAC3, OPUS, MP3, DTS) с настройкой битрейта и профилей.
- **Даунмикс** — понижение 5.1/7.1 до стерео (DEE, FFmpeg).
- **Пересадка дорожек** — совмещение аудиодорожек с визуализацией осциллограммы.
- **Разделение каналов, смена скорости (PAL ↔ NTSC), сдвиг по времени.**

### Субтитры

- **Конвертация** — ASS/SRT в WebVTT, очистка тегов, предпросмотр результата.
- **Сдвиг таймингов** — ASS, SRT, VTT, SSA; калькулятор сдвига в стиле Aegisub.
- **Распознавание речи** — Whisper (CUDA/CPU).

### Сеть и анализ

- **Загрузка медиа** — `yt-dlp` с выбором качества.
- **Анализ битрейта** — просмотр графика битрейта видеопотока.

Очереди обработки независимы: скрипты допускается запускать параллельно, каждая очередь имеет собственный прогресс и отмену. Удаление файла из очереди немедленно прекращает его обработку.

---

## Архитектура

| Аспект | Решение |
|---|---|
| UI | WinUI 3 / Windows App SDK 2.1, MVVM (`CommunityToolkit.Mvvm`) |
| Зависимости | DI-контейнер (`Microsoft.Extensions.DependencyInjection`), внедрение через конструктор |
| Процессы | Открытая строка запуска в журнале, гарантированное завершение дочерних процессов при отмене и выходе |
| Логирование | Структурированный русскоязычный журнал, ротация файлов, аварийный приёмник |
| Тесты | MSTest + Moq + FluentAssertions, 2200+ тестов |

---

## Сборка из исходников

Требования: .NET 10 SDK, Python 3.12+, Inno Setup 6 (для установщика).

```bash
git clone https://github.com/krnzhnr/k-tools.git
cd k-tools
dotnet build KTools.slnx -c Debug -p:Platform=x64
dotnet test KTools.slnx -c Debug -p:Platform=x64
```

Релизный установщик:

```bash
python build_csharp.py
```

Готовый установщик создаётся в каталоге `setup_output/`.

---

## Лицензия

MIT. Подробности — в файле [LICENSE](LICENSE).
