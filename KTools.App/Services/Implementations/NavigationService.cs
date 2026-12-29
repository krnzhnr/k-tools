// -*- coding: utf-8 -*-
using KTools_App.Services.Contracts;
using KTools_App.UI;

using Microsoft.UI.Xaml.Controls;

namespace KTools_App.Services.Implementations;

/// <summary>
/// Реализация службы навигации на основе WinUI 3 Frame.
/// Управляет переходами между страницами и предоставляет событие Navigated
/// для синхронизации состояния NavigationView в MainPage.
/// </summary>
public sealed class NavigationService : INavigationService
{
    private readonly UiPageContext? _pageContext;
    private Frame? _frame;

    /// <summary>
    /// Инициализирует службу навигации сервисами UI-слоя из корня композиции.
    /// Контекст упаковывается в параметр навигации при каждом переходе.
    /// </summary>
    /// <param name="pageContext">Сервисы UI-слоя для страниц навигации.</param>
    public NavigationService(UiPageContext pageContext)
    {
        _pageContext = pageContext ?? throw new ArgumentNullException(nameof(pageContext));
    }

    /// <summary>
    /// Создаёт службу навигации без контекста страниц для headless-проверок
    /// контракта без фрейма (в рабочем приложении контекст передаёт DI).
    /// </summary>
    public NavigationService()
    {
    }

    /// <summary>
    /// Устанавливает или возвращает корневой фрейм навигации.
    /// При установке автоматически подписывается на событие Navigated фрейма.
    /// </summary>
    public Frame? Frame
    {
        get => _frame;
        set
        {
            if (_frame != null)
            {
                _frame.Navigated -= OnFrameNavigated;
            }

            _frame = value;

            if (_frame != null)
            {
                _frame.Navigated += OnFrameNavigated;
            }
        }
    }

    /// <inheritdoc />
    public bool CanGoBack => _frame?.CanGoBack ?? false;

    /// <inheritdoc />
    public event EventHandler<string>? Navigated;

    /// <inheritdoc />
    public void NavigateTo(Type pageType, object? parameter = null)
    {
        if (_frame == null)
        {
            throw new InvalidOperationException(
                "Фрейм навигации не инициализирован. "
                + "Установите свойство Frame перед вызовом NavigateTo.");
        }

        _frame.Navigate(
            pageType,
            _pageContext is null ? parameter : new PageNavigationParameter(_pageContext, parameter));
    }

    /// <inheritdoc />
    public void GoBack()
    {
        if (_frame?.CanGoBack == true)
        {
            _frame.GoBack();
        }
    }

    /// <summary>
    /// Внутренний обработчик события навигации фрейма.
    /// Транслирует событие WinUI Navigated в абстрактный интерфейсный контракт.
    /// </summary>
    private void OnFrameNavigated(
        object sender,
        Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        Navigated?.Invoke(
            this,
            e.SourcePageType.Name);
    }
}
