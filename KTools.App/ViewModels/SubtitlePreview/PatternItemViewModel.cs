// -*- coding: utf-8 -*-
using CommunityToolkit.Mvvm.ComponentModel;

namespace KTools_App.ViewModels;

/// <summary>
/// Представляет один паттерн регулярного выражения для фильтрации текста.
/// </summary>
public sealed class PatternItemViewModel : ObservableObject
{
    private string _word = string.Empty;
    private bool _active = true;
    private int _deleteModeIndex = 0; // 0 = Удалять совпадения (only_part = true), 1 = Удалять строки с совпадениями (only_part = false)
    private string _sampleText = string.Empty;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _sampleTextDebounceTimer;

    public string Word
    {
        get => _word;
        set
        {
            if (SetProperty(ref _word, value))
            {
                ScheduleUpdateSampleText();
            }
        }
    }

    public bool Active
    {
        get => _active;
        set => SetProperty(ref _active, value);
    }

    public int DeleteModeIndex
    {
        get => _deleteModeIndex;
        set
        {
            if (SetProperty(ref _deleteModeIndex, value))
            {
                OnPropertyChanged(nameof(OnlyPart));
            }
        }
    }

    public bool OnlyPart
    {
        get => _deleteModeIndex == 0;
        set => DeleteModeIndex = value ? 0 : 1;
    }

    public string SampleText
    {
        get => _sampleText;
        private set => SetProperty(ref _sampleText, value);
    }

    public PatternItemViewModel(string word, bool active, bool onlyPart)
    {
        _word = word;
        _active = active;
        _deleteModeIndex = onlyPart ? 0 : 1;
        UpdateSampleText();
    }

    private void ScheduleUpdateSampleText()
    {
        if (string.IsNullOrWhiteSpace(_word))
        {
            if (_sampleTextDebounceTimer != null)
            {
                _sampleTextDebounceTimer.Stop();
            }
            UpdateSampleText();
            return;
        }

        if (_sampleTextDebounceTimer == null)
        {
            try
            {
                _sampleTextDebounceTimer = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
                _sampleTextDebounceTimer.Interval = TimeSpan.FromMilliseconds(300);
                _sampleTextDebounceTimer.IsRepeating = false;
                _sampleTextDebounceTimer.Tick += (s, e) => UpdateSampleText();
            }
            catch
            {
                _sampleTextDebounceTimer = null;
                UpdateSampleText();
                return;
            }
        }

        _sampleTextDebounceTimer.Stop();
        _sampleTextDebounceTimer.Start();
    }

    private void UpdateSampleText()
    {
        if (string.IsNullOrWhiteSpace(_word))
        {
            SampleText = string.Empty;
            return;
        }

        try
        {
            _ = new System.Text.RegularExpressions.Regex(_word);
        }
        catch (System.ArgumentException)
        {
            SampleText = "Некорректный regex";
            return;
        }

        try
        {
            string farePattern = EscapeFareSpecialChars(_word);
            var xeger = new Fare.Xeger(farePattern);
            string generated = xeger.Generate();

            if (string.IsNullOrEmpty(generated))
            {
                SampleText = "Пример: (пустая строка)";
            }
            else
            {
                SampleText = $"Пример совпадения: \"{generated}\"";
            }
        }
        catch (System.Exception)
        {
            SampleText = "Сложный regex (пример недоступен)";
        }
    }

    private static string EscapeFareSpecialChars(string pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return pattern;

        var sb = new System.Text.StringBuilder();
        int backslashCount = 0;
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '\\')
            {
                backslashCount++;
            }
            else
            {
                if (c == '&' || c == '~')
                {
                    if (backslashCount % 2 == 0)
                    {
                        sb.Append('\\');
                    }
                }
                backslashCount = 0;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }
}
