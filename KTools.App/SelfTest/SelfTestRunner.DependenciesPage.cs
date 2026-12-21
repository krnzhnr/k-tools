// -*- coding: utf-8 -*-
using System.Collections.ObjectModel;

using KTools_App.Core;
using KTools_App.Models;
using KTools_App.Services.Contracts;
using KTools_App.UI.Pages;
using KTools_App.ViewModels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    /// <summary>Ожидание наполнения списков компонентов и построения карточек.</summary>
    private static readonly TimeSpan DependenciesPageTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Шаг dependencies-page: открывает страницу «Компоненты» выбором пункта бокового
    /// меню (тег dependencies), проверяет заголовок шапки, состав списков обязательных
    /// и дополнительных компонентов (сверяет с реестром DependencyManager, а не с
    /// захардкоженным перечнем), отображение статусов и непустой текст видимых
    /// карточек. Кнопку «Проверить обновления» не нажимает: её команда RefreshAll
    /// ходит в сеть и может запустить автообновление установленных yt-dlp/whisper,
    /// поэтому проверяется только доступность команды и заполненность локальных
    /// статусов. Кнопки установки и открытия папки не нажимаются. В конце
    /// приложение возвращается на главную.
    /// </summary>
    private static async Task<string?> CheckDependenciesPageAsync(Window window, MainPage mainPage)
    {
        if (!mainPage.SelectNavItemForSelfTest(DependenciesNavTag))
        {
            return $"пункт меню «{DependenciesNavTag}» не найден в NavigationView";
        }

        DependencySetupPage? page = null;
        bool opened = await WaitUntilAsync(
            () =>
            {
                page = FindDescendant<DependencySetupPage>(window.Content);
                return page is not null && page.IsLoaded && IsHeaderTitle(mainPage, DependenciesHeaderTitle);
            },
            NavigationTimeout);
        if (!opened || page is null)
        {
            return $"пункт меню «{DependenciesNavTag}»: ожидалась страница DependencySetupPage " +
                $"с заголовком «{DependenciesHeaderTitle}», фактически {ReadCurrentPageName(mainPage)} " +
                $"с заголовком «{ReadHeaderTitle(mainPage)}»";
        }

        string? checksError = null;
        string? homeError = null;
        try
        {
            checksError = await CheckDependenciesPageScenarioAsync(page);
        }
        finally
        {
            // Возврат на главную выполняем при любом исходе проверок, чтобы
            // следующие шаги не зависели от текущей страницы.
            homeError = await ReturnToHomeAsync(window, mainPage);
        }

        return checksError ?? homeError;
    }

    /// <summary>
    /// Сценарий шага dependencies-page: состав списков и их совпадение с реестром
    /// зависимостей, статусы в модели представления, видимые карточки с непустым
    /// текстом и доступность кнопки проверки обновлений без нажатия.
    /// </summary>
    private static async Task<string?> CheckDependenciesPageScenarioAsync(DependencySetupPage page)
    {
        DependencySetupViewModel viewModel = page.ViewModel;
        IDependencyManager manager = page.DependencyManagerForSelfTest;
        IReadOnlyList<DependencyInfo> registry = manager.GetRegistry();
        if (registry.Count == 0)
        {
            return "реестр зависимостей пуст";
        }

        ItemsControl requiredList = page.RequiredItemsControlForSelfTest;
        ItemsControl optionalList = page.OptionalItemsControlForSelfTest;

        string? compositionProblem = null;
        bool compositionReady = await WaitUntilAsync(
            () =>
            {
                requiredList.UpdateLayout();
                optionalList.UpdateLayout();
                compositionProblem = ValidateDependenciesComposition(requiredList, optionalList, viewModel, registry, manager);
                return compositionProblem is null;
            },
            DependenciesPageTimeout);
        if (!compositionReady)
        {
            return compositionProblem ?? "состав списков компонентов не сошёлся с реестром зависимостей";
        }

        string? requiredCardsProblem = await WaitForDependencyCardsAsync(
            requiredList,
            viewModel.RequiredDependencies,
            "обязательных");
        if (requiredCardsProblem is not null)
        {
            return requiredCardsProblem;
        }

        string? optionalCardsProblem = await WaitForDependencyCardsAsync(
            optionalList,
            viewModel.OptionalDependencies,
            "дополнительных");
        if (optionalCardsProblem is not null)
        {
            return optionalCardsProblem;
        }

        // RefreshAll сначала обновляет локальные статусы (RefreshAllStatuses), затем
        // ждёт сетевую проверку обновлений (CheckAllDependencyUpdatesAsync(force: true)):
        // запросы к GitHub API с десятисекундными таймаутами и, при расхождении версий,
        // автоматическую установку обновлений yt-dlp/whisper. Нажатие меняло бы
        // установленные компоненты, поэтому проверяется только доступность команды.
        Button? refreshButton = page.RefreshButtonForSelfTest;
        if (refreshButton is null)
        {
            return "кнопка «RefreshButton» не найдена на странице компонентов";
        }

        if (!refreshButton.IsEnabled)
        {
            return "кнопка «RefreshButton» недоступна";
        }

        if (!viewModel.RefreshAllCommand.CanExecute(null))
        {
            return "команда RefreshAllCommand недоступна (CanExecute = false)";
        }

        if (!ReferenceEquals(refreshButton.Command, viewModel.RefreshAllCommand))
        {
            return "кнопка «RefreshButton» не привязана к команде RefreshAllCommand";
        }

        return null;
    }

    /// <summary>
    /// Сверяет состав списков компонентов с моделью представления и реестром
    /// зависимостей: каждый элемент реестра присутствует ровно в своей группе
    /// (обязательной или дополнительной), имена совпадают, а статус заполнен из
    /// локальных данных менеджера и отображается ожидаемым текстом.
    /// </summary>
    private static string? ValidateDependenciesComposition(
        ItemsControl requiredList,
        ItemsControl optionalList,
        DependencySetupViewModel viewModel,
        IReadOnlyList<DependencyInfo> registry,
        IDependencyManager manager)
    {
        string? error = ValidateDependencySourceItems(requiredList, viewModel.RequiredDependencies, "обязательных");
        if (error is not null)
        {
            return error;
        }

        error = ValidateDependencySourceItems(optionalList, viewModel.OptionalDependencies, "дополнительных");
        if (error is not null)
        {
            return error;
        }

        int total = viewModel.RequiredDependencies.Count + viewModel.OptionalDependencies.Count;
        if (total != registry.Count)
        {
            return $"в списках страницы {total} компонент(ов), в реестре зависимостей {registry.Count}";
        }

        foreach (DependencyInfo dependency in registry)
        {
            DependencyVM? match = viewModel.RequiredDependencies
                .Concat(viewModel.OptionalDependencies)
                .FirstOrDefault(vm => string.Equals(vm.Info.Key, dependency.Key, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return $"компонент «{dependency.Key}» из реестра отсутствует в списках страницы";
            }

            if (!string.Equals(match.Info.DisplayName, dependency.DisplayName, StringComparison.Ordinal))
            {
                return $"компонент «{dependency.Key}»: имя «{match.Info.DisplayName}» не совпадает с реестром «{dependency.DisplayName}»";
            }

            bool inRequiredGroup = viewModel.RequiredDependencies.Contains(match);
            if (inRequiredGroup != dependency.IsRequired)
            {
                return $"компонент «{dependency.Key}» ({dependency.DisplayName}) находится в списке " +
                    $"{(inRequiredGroup ? "обязательных" : "дополнительных")}, а в реестре IsRequired = {dependency.IsRequired}";
            }

            DependencyStatus managerStatus = manager.GetStatus(dependency.Key);
            if (match.Status != managerStatus)
            {
                return $"компонент «{dependency.Key}» ({dependency.DisplayName}): статус модели {match.Status}, " +
                    $"статус менеджера {managerStatus}";
            }

            string expectedStatusText = ExpectedDependencyStatusText(match);
            if (string.IsNullOrWhiteSpace(match.StatusText)
                || !string.Equals(match.StatusText, expectedStatusText, StringComparison.Ordinal))
            {
                return $"компонент «{dependency.Key}» ({dependency.DisplayName}): текст статуса «{match.StatusText}», " +
                    $"для состояния {match.Status} ожидался «{expectedStatusText}»";
            }
        }

        return null;
    }

    /// <summary>
    /// Проверяет, что список компонентов получил из источника те же элементы
    /// модели представления и в том же порядке.
    /// </summary>
    private static string? ValidateDependencySourceItems(
        ItemsControl list,
        ObservableCollection<DependencyVM> source,
        string groupName)
    {
        if (list.Items.Count != source.Count)
        {
            return $"список {groupName} компонентов: элементов в списке {list.Items.Count}, в модели {source.Count}";
        }

        for (int index = 0; index < source.Count; index++)
        {
            if (!ReferenceEquals(list.Items[index], source[index]))
            {
                return $"список {groupName} компонентов: элемент {index} не совпадает с моделью представления";
            }
        }

        return null;
    }

    /// <summary>
    /// Ждёт построения карточек списка и проверяет каждую видимую карточку:
    /// имя, описание, размер и статус заполнены и совпадают с моделью.
    /// </summary>
    private static async Task<string?> WaitForDependencyCardsAsync(
        ItemsControl list,
        IList<DependencyVM> items,
        string groupName)
    {
        string? problem = null;
        bool ready = await WaitUntilAsync(
            () =>
            {
                list.UpdateLayout();
                problem = ValidateDependencyCards(list, items, groupName);
                return problem is null;
            },
            DependenciesPageTimeout);
        return ready ? null : problem ?? $"карточки {groupName} компонентов не построились";
    }

    /// <summary>
    /// Проверяет видимые (построенные) карточки списка: непустой текст имени,
    /// описания, размера и статуса; ожидается хотя бы одна карточка для непустого
    /// списка. Непостроенные контейнеры (виртуализация за пределами видимой
    /// области) пропускаются — их содержимое сверяется по модели представления.
    /// </summary>
    private static string? ValidateDependencyCards(
        ItemsControl list,
        IList<DependencyVM> items,
        string groupName)
    {
        if (list.Items.Count != items.Count)
        {
            return $"список {groupName} компонентов: элементов в списке {list.Items.Count}, в модели {items.Count}";
        }

        int realized = 0;
        for (int index = 0; index < items.Count; index++)
        {
            DependencyObject? container = list.ContainerFromIndex(index);
            if (container is null)
            {
                continue;
            }

            DependencyVM item = items[index];
            realized++;
            var textBlocks = new List<TextBlock>();
            CollectDependencyCardTexts(container, textBlocks);

            bool statusFound = false;
            bool nameFound = false;
            bool descriptionFound = false;
            bool sizeFound = false;
            foreach (TextBlock textBlock in textBlocks)
            {
                string text = textBlock.Text ?? string.Empty;
                if (string.Equals(textBlock.Tag as string, "StatusText", StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(text) || !string.Equals(text, item.StatusText, StringComparison.Ordinal))
                    {
                        return $"карточка «{item.Info.Key}» ({groupName}): текст статуса «{text}», " +
                            $"в модели «{item.StatusText}»";
                    }

                    statusFound = true;
                }

                if (string.Equals(text, item.Info.DisplayName, StringComparison.Ordinal))
                {
                    nameFound = true;
                }

                if (string.Equals(text, item.Info.Description, StringComparison.Ordinal))
                {
                    descriptionFound = true;
                }

                if (string.Equals(text, item.SizeText, StringComparison.Ordinal))
                {
                    sizeFound = true;
                }
            }

            if (!statusFound)
            {
                return $"карточка «{item.Info.Key}» ({groupName}): не найден текст статуса «{item.StatusText}»";
            }

            if (!nameFound)
            {
                return $"карточка «{item.Info.Key}» ({groupName}): не найдено имя «{item.Info.DisplayName}»";
            }

            if (!descriptionFound)
            {
                return $"карточка «{item.Info.Key}» ({groupName}): не найдено описание";
            }

            if (!sizeFound)
            {
                return $"карточка «{item.Info.Key}» ({groupName}): не найден текст размера «{item.SizeText}»";
            }
        }

        if (items.Count > 0 && realized == 0)
        {
            return $"список {groupName} компонентов: ни одна карточка не построена (элементов {items.Count})";
        }

        return null;
    }

    /// <summary>
    /// Собирает текстовые блоки карточки компонента обходом визуального дерева.
    /// </summary>
    private static void CollectDependencyCardTexts(DependencyObject parent, List<TextBlock> result)
    {
        int children = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < children; i++)
        {
            DependencyObject child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is TextBlock textBlock)
            {
                result.Add(textBlock);
            }

            CollectDependencyCardTexts(child, result);
        }
    }

    /// <summary>
    /// Ожидаемый текст статуса компонента — тот же, что отдаёт DependencyVM.StatusText
    /// (фактические тексты из модели представления, не выдуманные эталоны).
    /// </summary>
    private static string ExpectedDependencyStatusText(DependencyVM viewModel)
    {
        return viewModel.Status switch
        {
            DependencyStatus.Installed => viewModel.IsUpdateAvailable ? "Доступно обновление" : "Установлено",
            DependencyStatus.NotInstalled => "Не установлено",
            DependencyStatus.Downloading => "Загрузка архива...",
            DependencyStatus.Extracting => "Распаковка архива...",
            DependencyStatus.Error => "Ошибка установки",
            _ => "Неизвестный статус"
        };
    }
}
