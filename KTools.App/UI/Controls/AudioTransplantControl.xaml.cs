// -*- coding: utf-8 -*-
using KTools_App.Core;
using KTools_App.Diagnostics;
using KTools_App.Scripts;
using KTools_App.Services.Contracts;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Windows.ApplicationModel.DataTransfer;

namespace KTools_App.UI.Controls;

/// <summary>
/// Компонент интерфейса для управления пересадкой аудиодорожки в стиле DubSwap.
/// Содержит карточки выбора файлов с поддержкой Drag and Drop, выбора отдельных аудиодорожек и выравнивания.
/// Все комментарии, логи и исключения выполнены на русском языке в соответствии с регламентом.
/// </summary>
public sealed partial class AudioTransplantControl : UserControl
{
    private const string SourceName = nameof(AudioTransplantControl);
    private readonly IMediaProbeService _mediaProbeService;
    private readonly ISettingsManager _settingsManager;
    private readonly ILogService _logService;
    private readonly IDialogService _dialogService;
    private readonly IAudioWaveformService _audioWaveformService;
    private AbstractScript? _activeScript;
    private bool _isUpdatingUi = false;

    // Защита от гонки проб дорожек при быстром вводе пути (ишью #90).
    // Каждая сторона имеет свой CTS и порядковый номер пробы: опоздавшая проба
    // после await сверяется с актуальным номером и текстом поля и отбрасывается.
    // Все обращения выполняются в UI-потоке, поэтому блокировки не требуются.
    private CancellationTokenSource? _sourceProbeCts;
    private CancellationTokenSource? _destProbeCts;
    private int _sourceProbeSeq;
    private int _destProbeSeq;
    private const int ProbeDebounceMs = 250;

    /// <summary>
    /// Активный скрипт пересадки аудио.
    /// </summary>
    public AbstractScript? ActiveScript
    {
        get => _activeScript;
        set
        {
            _activeScript = value;
            if (_activeScript is AudioTransplantScript script)
            {
                _isUpdatingUi = true;
                try
                {
                    SourcePathTextBox.Text = script.SourceFilePath;
                    DestPathTextBox.Text = script.DestFilePath;
                    SubtitlesPathTextBox.Text = script.SubtitlesFilePath;

                    UpdateShiftStatusText(script.ShiftMs);
                }
                finally
                {
                    _isUpdatingUi = false;
                }

                if (!string.IsNullOrWhiteSpace(SourcePathTextBox.Text) && File.Exists(SourcePathTextBox.Text.Trim()))
                {
                    CancelSourceProbe();
                    _sourceProbeCts = new CancellationTokenSource();
                    _ = PopulateSourceTracksAsync(SourcePathTextBox.Text.Trim(), _sourceProbeSeq, _sourceProbeCts.Token);
                }

                if (!string.IsNullOrWhiteSpace(DestPathTextBox.Text) && File.Exists(DestPathTextBox.Text.Trim()))
                {
                    string trimmedDest = DestPathTextBox.Text.Trim();
                    if (_activeScript.FilesQueue.Count == 0 || _activeScript.FilesQueue[0].FilePath != trimmedDest)
                    {
                        _activeScript.FilesQueue.Clear();
                        _activeScript.FilesQueue.Add(new FileQueueItem(trimmedDest, _settingsManager));
                    }
                    CancelDestProbe();
                    _destProbeCts = new CancellationTokenSource();
                    _ = PopulateDestTracksAsync(trimmedDest, _destProbeSeq, _destProbeCts.Token);
                }
            }
        }
    }

    /// <summary>
    /// Инициализирует контрол пересадки аудио зависимостями, переданными рабочей панелью.
    /// </summary>
    /// <param name="mediaProbeService">Служба зондирования медиаконтейнеров.</param>
    /// <param name="settingsManager">Менеджер настроек приложения.</param>
    /// <param name="logService">Журнал приложения.</param>
    /// <param name="dialogService">Служба диалоговых окон.</param>
    /// <param name="audioWaveformService">Служба осциллограмм аудио.</param>
    public AudioTransplantControl(
        IMediaProbeService mediaProbeService,
        ISettingsManager settingsManager,
        ILogService logService,
        IDialogService dialogService,
        IAudioWaveformService audioWaveformService)
    {
        InitializeComponent();
        _mediaProbeService = mediaProbeService ?? throw new ArgumentNullException(nameof(mediaProbeService));
        _settingsManager = settingsManager ?? throw new ArgumentNullException(nameof(settingsManager));
        _logService = logService ?? throw new ArgumentNullException(nameof(logService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _audioWaveformService = audioWaveformService ?? throw new ArgumentNullException(nameof(audioWaveformService));
    }

    #region Drag & Drop обработчики

    private void Card_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.IsCaptionVisible = false;
        e.Handled = true;
    }

    private void SourceCard_Drop(object sender, DragEventArgs e)
    {
        UiEventGuard.Run(_logService, SourceName, async () =>
        {
            e.Handled = true;
            var files = await GetDroppedFilesAsync(e);
            if (files.Count > 0)
            {
                SourcePathTextBox.Text = files[0];
            }
        });
    }

    private void DestCard_Drop(object sender, DragEventArgs e)
    {
        UiEventGuard.Run(_logService, SourceName, async () =>
        {
            e.Handled = true;
            var files = await GetDroppedFilesAsync(e);
            if (files.Count > 0)
            {
                DestPathTextBox.Text = files[0];
            }
        });
    }

    private void SubtitlesCard_Drop(object sender, DragEventArgs e)
    {
        UiEventGuard.Run(_logService, SourceName, async () =>
        {
            e.Handled = true;
            var files = await GetDroppedFilesAsync(e);
            if (files.Count > 0)
            {
                SubtitlesPathTextBox.Text = files[0];
            }
        });
    }

    private static async Task<List<string>> GetDroppedFilesAsync(DragEventArgs e)
    {
        var result = new List<string>();
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var item in items)
            {
                if (item is Windows.Storage.StorageFile file)
                {
                    result.Add(file.Path);
                }
            }
        }
        return result;
    }

    #endregion

    #region Кнопки Обзора Файлов

    private void BrowseSource_Click(object sender, RoutedEventArgs e)
    {
        UiEventGuard.Run(_logService, SourceName, async () =>
        {
            string? file = await PickSingleFileAsync(new[] { ".mkv", ".mp4", ".avi", ".m2ts", ".ts", ".wav", ".flac", ".mp3", ".aac", ".ac3", ".dts", ".mka" });
            if (!string.IsNullOrEmpty(file))
            {
                SourcePathTextBox.Text = file;
            }
        });
    }

    private void BrowseDest_Click(object sender, RoutedEventArgs e)
    {
        UiEventGuard.Run(_logService, SourceName, async () =>
        {
            string? file = await PickSingleFileAsync(new[] { ".mkv", ".mp4", ".avi", ".m2ts", ".ts", ".webm" });
            if (!string.IsNullOrEmpty(file))
            {
                DestPathTextBox.Text = file;
            }
        });
    }

    private void BrowseSubtitles_Click(object sender, RoutedEventArgs e)
    {
        UiEventGuard.Run(_logService, SourceName, async () =>
        {
            string? file = await PickSingleFileAsync(new[] { ".ass", ".srt", ".vtt", ".ssa" });
            if (!string.IsNullOrEmpty(file))
            {
                SubtitlesPathTextBox.Text = file;
            }
        });
    }

    private void ClearSubtitles_Click(object sender, RoutedEventArgs e)
    {
        SubtitlesPathTextBox.Text = string.Empty;
    }

    private static async Task<string?> PickSingleFileAsync(string[] extensions)
    {
        if (App.CurrentMainWindow == null)
        {
            return null;
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.CurrentMainWindow);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(windowId)
        {
            ViewMode = Microsoft.Windows.Storage.Pickers.PickerViewMode.List,
            SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.ComputerFolder
        };

        foreach (var ext in extensions)
        {
            picker.FileTypeFilter.Add(ext);
        }

        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    #endregion

    #region Изменение текстов и сканирование дорожек

    /// <summary>
    /// Проверяет, можно ли применять результат завершившейся пробы дорожек.
    /// Проба применяется только если она последняя запущенная и её путь совпадает
    /// с текущим текстом поля: иначе быстрый ввод перемешивает дорожки (ишью #90).
    /// </summary>
    public static bool ShouldApplyProbeResult(int probeSeq, int currentSeq, string? probedPath, string? currentPath)
    {
        if (probeSeq != currentSeq)
        {
            return false;
        }

        return string.Equals(probedPath?.Trim(), currentPath?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Отменяет активную пробу источника и обесценивает её порядковый номер.
    /// </summary>
    private void CancelSourceProbe()
    {
        _sourceProbeCts?.Cancel();
        _sourceProbeCts?.Dispose();
        _sourceProbeCts = null;
        _sourceProbeSeq++;
    }

    /// <summary>
    /// Отменяет активную пробу целевого видео и обесценивает её порядковый номер.
    /// </summary>
    private void CancelDestProbe()
    {
        _destProbeCts?.Cancel();
        _destProbeCts?.Dispose();
        _destProbeCts = null;
        _destProbeSeq++;
    }

    private void SourcePathTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UiEventGuard.Run(_logService, SourceName, async () =>
        {
            if (_isUpdatingUi || _activeScript is not AudioTransplantScript script) return;

            string path = SourcePathTextBox.Text.Trim();
            script.SourceFilePath = path;

            if (!File.Exists(path))
            {
                CancelSourceProbe();
                SourceTrackComboBox.Items.Clear();
                SourceTrackComboBox.PlaceholderText = "Сначала выберите файл источника...";
                return;
            }

            // Debounce быстрого ввода: предыдущая отложенная проба отменяется,
            // актуальная забирает свежий порядковый номер (ишью #90).
            CancelSourceProbe();
            _sourceProbeCts = new CancellationTokenSource();
            CancellationToken probeToken = _sourceProbeCts.Token;
            int probeSeq = _sourceProbeSeq;

            try
            {
                await Task.Delay(ProbeDebounceMs, probeToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await PopulateSourceTracksAsync(path, probeSeq, probeToken);
        });
    }

    private async Task PopulateSourceTracksAsync(string filePath, int probeSeq, CancellationToken probeToken)
    {
        SourceTrackComboBox.Items.Clear();
        SourceTrackComboBox.PlaceholderText = "Анализ дорожек источника...";

        try
        {
            // Токен актуальной пробы пробрасывается в зонд (ишью #90, #122):
            // смена пути отменяет сам ffprobe, а не только применение результата.
            var mediaStructure = await _mediaProbeService.ProbeAsync(filePath, probeToken);
            // Сверка после await (ишью #90): опоздавшая проба список не трогает.
            if (probeToken.IsCancellationRequested || !ShouldApplyProbeResult(probeSeq, _sourceProbeSeq, filePath, SourcePathTextBox.Text))
            {
                return;
            }
            if (mediaStructure != null && mediaStructure.Tracks.Count > 0)
            {
                var audioTracks = mediaStructure.Tracks.Where(t => t.TrackType.Equals("audio", StringComparison.OrdinalIgnoreCase)).ToList();
                if (audioTracks.Count > 0)
                {
                    int ffmpegIndex = 0;
                    foreach (var track in audioTracks)
                    {
                        string lang = string.IsNullOrWhiteSpace(track.Language) ? "und" : track.Language;
                        string title = string.IsNullOrWhiteSpace(track.Name) ? "" : $" ({track.Name})";
                        string label = $"[Дорожка #{ffmpegIndex}] [{lang}] {track.Codec.ToUpperInvariant()} - {track.Channels} кан.{title}";

                        SourceTrackComboBox.Items.Add(new ComboBoxItem { Content = label, Tag = ffmpegIndex });
                        ffmpegIndex++;
                    }

                    int savedTrackIndex = (_activeScript is AudioTransplantScript script) ? script.SourceTrackIndex : 0;
                    int selectedIndex = 0;
                    for (int i = 0; i < SourceTrackComboBox.Items.Count; i++)
                    {
                        if (SourceTrackComboBox.Items[i] is ComboBoxItem item && item.Tag is int tagIdx && tagIdx == savedTrackIndex)
                        {
                            selectedIndex = i;
                            break;
                        }
                    }
                    SourceTrackComboBox.SelectedIndex = selectedIndex;
                    return;
                }
            }

            SourceTrackComboBox.Items.Add(new ComboBoxItem { Content = "[Дорожка #0] Исходное аудио", Tag = 0 });
            SourceTrackComboBox.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            // Ошибка устаревшей пробы не должна затирать актуальный список значением по умолчанию.
            if (probeToken.IsCancellationRequested || !ShouldApplyProbeResult(probeSeq, _sourceProbeSeq, filePath, SourcePathTextBox.Text))
            {
                return;
            }

            _logService.Write(
                "ui.audio_transplant.source_scan_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                $"Дорожки источника '{LogProps.FileName(filePath)}' просканировать не удалось, выбрана дорожка по умолчанию",
                ex,
                SourceName,
                properties: LogProps
                    .Create("InputName", LogProps.FileName(filePath))
                    .With("ErrorCode", "SOURCE_SCAN_FAILED"));
            SourceTrackComboBox.Items.Add(new ComboBoxItem { Content = "[Дорожка #0] Исходное аудио", Tag = 0 });
            SourceTrackComboBox.SelectedIndex = 0;
        }
    }

    private void DestPathTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UiEventGuard.Run(_logService, SourceName, async () =>
        {
            if (_isUpdatingUi || _activeScript is not AudioTransplantScript script) return;

            string path = DestPathTextBox.Text.Trim();
            script.DestFilePath = path;

            script.FilesQueue.Clear();
            if (!File.Exists(path))
            {
                CancelDestProbe();
                DestTrackComboBox.Items.Clear();
                DestTrackComboBox.PlaceholderText = "Сначала выберите целевое видео...";
                return;
            }

            script.FilesQueue.Add(new FileQueueItem(path, _settingsManager));

            // Debounce быстрого ввода: предыдущая отложенная проба отменяется,
            // актуальная забирает свежий порядковый номер (ишью #90).
            CancelDestProbe();
            _destProbeCts = new CancellationTokenSource();
            CancellationToken probeToken = _destProbeCts.Token;
            int probeSeq = _destProbeSeq;

            try
            {
                await Task.Delay(ProbeDebounceMs, probeToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await PopulateDestTracksAsync(path, probeSeq, probeToken);
        });
    }

    private async Task PopulateDestTracksAsync(string filePath, int probeSeq, CancellationToken probeToken)
    {
        DestTrackComboBox.Items.Clear();
        DestTrackComboBox.PlaceholderText = "Анализ дорожек целевого видео...";

        try
        {
            // Токен актуальной пробы пробрасывается в зонд (ишью #90, #122):
            // смена пути отменяет сам ffprobe, а не только применение результата.
            var mediaStructure = await _mediaProbeService.ProbeAsync(filePath, probeToken);
            // Сверка после await (ишью #90): опоздавшая проба список не трогает.
            if (probeToken.IsCancellationRequested || !ShouldApplyProbeResult(probeSeq, _destProbeSeq, filePath, DestPathTextBox.Text))
            {
                return;
            }
            if (mediaStructure != null && mediaStructure.Tracks.Count > 0)
            {
                var audioTracks = mediaStructure.Tracks.Where(t => t.TrackType.Equals("audio", StringComparison.OrdinalIgnoreCase)).ToList();
                if (audioTracks.Count > 0)
                {
                    int ffmpegIndex = 0;
                    foreach (var track in audioTracks)
                    {
                        string lang = string.IsNullOrWhiteSpace(track.Language) ? "und" : track.Language;
                        string title = string.IsNullOrWhiteSpace(track.Name) ? "" : $" ({track.Name})";
                        string label = $"[Дорожка #{ffmpegIndex}] [{lang}] {track.Codec.ToUpperInvariant()} - {track.Channels} кан.{title}";

                        DestTrackComboBox.Items.Add(new ComboBoxItem { Content = label, Tag = ffmpegIndex });
                        ffmpegIndex++;
                    }

                    int savedTrackIndex = (_activeScript is AudioTransplantScript script) ? script.DestTrackIndex : 0;
                    int selectedIndex = 0;
                    for (int i = 0; i < DestTrackComboBox.Items.Count; i++)
                    {
                        if (DestTrackComboBox.Items[i] is ComboBoxItem item && item.Tag is int tagIdx && tagIdx == savedTrackIndex)
                        {
                            selectedIndex = i;
                            break;
                        }
                    }
                    DestTrackComboBox.SelectedIndex = selectedIndex;
                    return;
                }
            }

            DestTrackComboBox.Items.Add(new ComboBoxItem { Content = "[Дорожка #0] Основное аудио", Tag = 0 });
            DestTrackComboBox.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            // Ошибка устаревшей пробы не должна затирать актуальный список значением по умолчанию.
            if (probeToken.IsCancellationRequested || !ShouldApplyProbeResult(probeSeq, _destProbeSeq, filePath, DestPathTextBox.Text))
            {
                return;
            }

            _logService.Write(
                "ui.audio_transplant.target_scan_failed",
                LogLevel.Warning,
                LogStatus.Failed,
                $"Дорожки целевого видео '{LogProps.FileName(filePath)}' просканировать не удалось, выбрана дорожка по умолчанию",
                ex,
                SourceName,
                properties: LogProps
                    .Create("InputName", LogProps.FileName(filePath))
                    .With("ErrorCode", "TARGET_SCAN_FAILED"));
            DestTrackComboBox.Items.Add(new ComboBoxItem { Content = "[Дорожка #0] Основное аудио", Tag = 0 });
            DestTrackComboBox.SelectedIndex = 0;
        }
    }

    private void SubtitlesPathTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingUi || _activeScript is not AudioTransplantScript script) return;
        script.SubtitlesFilePath = SubtitlesPathTextBox.Text.Trim();
    }

    private void SourceTrackComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || _activeScript is not AudioTransplantScript script) return;
        if (SourceTrackComboBox.SelectedItem is ComboBoxItem item && item.Tag is int idx)
        {
            script.SourceTrackIndex = idx;
        }
    }

    private void DestTrackComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || _activeScript is not AudioTransplantScript script) return;
        if (DestTrackComboBox.SelectedItem is ComboBoxItem item && item.Tag is int idx)
        {
            script.DestTrackIndex = idx;
        }
    }

    private void OpenSyncWindowButton_Click(object sender, RoutedEventArgs e)
    {
        UiEventGuard.Run(_logService, SourceName, async () =>
        {
            string sourcePath = SourcePathTextBox.Text.Trim();
            string destPath = DestPathTextBox.Text.Trim();

            if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
            {
                await _dialogService.ShowMessageAsync("Файлы не выбраны", "Пожалуйста, сначала укажите существующий исходный файл (Этап 1).");
                return;
            }

            if (string.IsNullOrEmpty(destPath) || !File.Exists(destPath))
            {
                await _dialogService.ShowMessageAsync("Файлы не выбраны", "Пожалуйста, сначала укажите существующее целевое видео (Этап 2).");
                return;
            }

            int sourceTrackIndex = 0;
            if (SourceTrackComboBox.SelectedItem is ComboBoxItem sourceItem && sourceItem.Tag is int sIdx)
            {
                sourceTrackIndex = sIdx;
            }

            int destTrackIndex = 0;
            if (DestTrackComboBox.SelectedItem is ComboBoxItem destItem && destItem.Tag is int dIdx)
            {
                destTrackIndex = dIdx;
            }

            var syncWindow = new AudioSyncWindow(_audioWaveformService, destPath, destTrackIndex, sourcePath, sourceTrackIndex);

            syncWindow.Closed += (s, args) =>
            {
                if (syncWindow.IsConfirmed && _activeScript is AudioTransplantScript script)
                {
                    int userShift = syncWindow.UserShiftMs;
                    script.ShiftMs = userShift;
                    UpdateShiftStatusText(userShift);
                }
            };

            syncWindow.Activate();
        });
    }

    private void UpdateShiftStatusText(int shiftMs)
    {
        if (shiftMs == 0)
        {
            ShiftStatusTextBlock.Text = "Выбранный сдвиг: 0 мс (без сдвига)";
        }
        else
        {
            string sign = shiftMs > 0 ? "+" : "";
            ShiftStatusTextBlock.Text = $"Выбранный сдвиг: {sign}{shiftMs} мс";
        }
    }

    #endregion
}
