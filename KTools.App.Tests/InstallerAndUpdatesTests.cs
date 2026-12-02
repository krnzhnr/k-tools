// -*- coding: utf-8 -*-
using System;
using System.IO;
using FluentAssertions;
using KTools_App.Services.Implementations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace KTools_App.Tests;

/// <summary>
/// Комплексные тесты механизмов обновления и сценариев Inno Setup,
/// предотвращающих нежелательное пересоздание ярлыка приложения на рабочем столе.
/// Все комментарии и тестовые утверждения оформлены строго на русском языке.
/// </summary>
[TestClass]
public sealed class InstallerAndUpdatesTests
{
    private static string GetRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "KTools.slnx")) && !File.Exists(Path.Combine(dir.FullName, "KTools.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new DirectoryNotFoundException("Не удалось найти корень репозитория с файлом KTools.slnx.");
    }

    /// <summary>
    /// Возвращает путь к сгенерированному скрипту инсталлятора либо помечает тест неприменимым:
    /// KTools_CSharp.iss генерируется build_csharp.py и не отслеживается в Git.
    /// </summary>
    private static string GetInstallerScriptPath()
    {
        string root = GetRepositoryRoot();
        string issPath = Path.Combine(root, "KTools_CSharp.iss");

        if (!File.Exists(issPath))
        {
            Assert.Inconclusive(
                "KTools_CSharp.iss отсутствует: файл генерируется скриптом build_csharp.py " +
                "и не отслеживается в Git. Запустите сборку инсталлятора для выполнения проверки.");
        }

        return issPath;
    }

    /// <summary>
    /// Проверяет, что аргументы фонового обновления в UpdateService содержат флаг исключения задачи ярлыка рабочего стола.
    /// </summary>
    [TestMethod]
    public void SilentUpdateArguments_DefaultConfiguration_ContainsDesktopIconExclusion()
    {
        // Arrange & Act
        string arguments = UpdateService.SilentUpdateInstallerArguments;

        // Assert
        arguments.Should().NotBeNullOrWhiteSpace("аргументы установщика должны быть объявлены");
        arguments.Should().Contain("/SILENT", "установка обновлений должна запускаться в тихом режиме");
        arguments.Should().Contain("/SUPPRESSMSGBOXES", "диалоговые окна установщика должны быть подавлены");
        arguments.Should().Contain("/MERGETASKS=\"!desktopicon\"", "задача desktopicon должна быть явно исключена при тихом обновлении");
    }

    /// <summary>
    /// Проверяет, что в скрипте Inno Setup задача desktopicon по умолчанию выключена:
    /// ярлык создаётся только по явной отметке пользователя или при обновлении поверх существующего.
    /// </summary>
    [TestMethod]
    public void InnoSetupScript_DesktopIconTask_IsUncheckedByDefault()
    {
        // Arrange
        string issPath = GetInstallerScriptPath();

        // Act
        string issContent = File.ReadAllText(issPath);

        // Assert
        issContent.Should().Contain("Name: \"desktopicon\"", "скрипт должен определять задачу desktopicon");
        issContent.Should().MatchRegex(
            @"(?s)Name:\s*""desktopicon"";.*?Flags:\s*unchecked\b",
            "задача desktopicon обязана быть выключена по умолчанию (Flags: unchecked)");
        issContent.Should().NotContain("checkedonce",
            "флаг checkedonce запрещён: он включает отметку при первой установке");
    }

    /// <summary>
    /// Проверяет, что запись ярлыка на рабочем столе содержит условие Check: ShouldCreateDesktopIcon.
    /// </summary>
    [TestMethod]
    public void InnoSetupScript_DesktopIconEntry_ContainsConditionalCheck()
    {
        // Arrange
        string issPath = GetInstallerScriptPath();

        // Act
        string issContent = File.ReadAllText(issPath);

        // Assert
        issContent.Should().MatchRegex(
            @"(?s)Name:\s*""\{autodesktop\}\\KTools"";.*?Tasks:\s*desktopicon;.*?Check:\s*ShouldCreateDesktopIcon",
            "запись ярлыка {autodesktop}\\KTools обязана иметь проверку Check: ShouldCreateDesktopIcon");
    }

    /// <summary>
    /// Проверяет реализацию вспомогательных функций проверки и синхронизации ярлыка в [Code] скрипта Inno Setup.
    /// </summary>
    [TestMethod]
    public void InnoSetupScript_CodeSection_ImplementsProtectionRoutines()
    {
        // Arrange
        string issPath = GetInstallerScriptPath();

        // Act
        string issContent = File.ReadAllText(issPath);

        // Assert
        issContent.Should().Contain("function ShouldCreateDesktopIcon: Boolean;", "должна быть объявлена функция ShouldCreateDesktopIcon");
        issContent.Should().Contain("function DesktopIconExists: Boolean;", "должна быть объявлена функция DesktopIconExists");
        issContent.Should().Contain("function IsAppInstalled: Boolean;", "должна быть объявлена функция IsAppInstalled");
        issContent.Should().Contain("procedure CurPageChanged(CurPageID: Integer);", "должна быть объявлена процедура CurPageChanged");
        issContent.Should().Contain("wpSelectTasks", "должна обрабатываться страница выбора задач wpSelectTasks");
        issContent.Should().Contain("WizardSelectTasks('!desktopicon')", "при отсутствии ярлыка задача должна программно сниматься");
    }

    /// <summary>
    /// Проверяет, что python-скрипт сборки build_csharp.py генерирует скрипт Inno Setup с защитой от пересоздания ярлыка.
    /// </summary>
    [TestMethod]
    public void BuildScript_InnoSetupTemplate_ContainsDesktopIconGuards()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");
        File.Exists(pyPath).Should().BeTrue("файл build_csharp.py должен существовать в корне проекта");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("Flags: unchecked", "шаблон генерации в build_csharp.py должен выключать задачу ярлыка по умолчанию");
        pyContent.Should().NotContain("checkedonce", "шаблон генерации не должен включать отметку ярлыка при первой установке");
        pyContent.Should().Contain("Check: ShouldCreateDesktopIcon", "шаблон генерации должен содержать вызов функции проверки ярлыка");
        pyContent.Should().Contain("function ShouldCreateDesktopIcon", "шаблон генерации должен определять функцию ShouldCreateDesktopIcon");
        pyContent.Should().Contain("function DesktopIconExists", "шаблон генерации должен определять функцию DesktopIconExists");
        pyContent.Should().Contain("WizardSelectTasks('!desktopicon')", "шаблон генерации должен снимать задачу при отсутствии ярлыка");
    }

    /// <summary>
    /// Проверяет, что миграция покрывает все исторические идентификаторы приложения:
    /// без полного списка старые установки остаются второй копией.
    /// </summary>
    [TestMethod]
    public void BuildScript_Migration_LegacyAppIdsPresent_ListsAllKnownIds()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("krnzhnr.ktools.v1", "миграция должна удалять версию 1.x (Python)");
        pyContent.Should().Contain("krnzhnr.ktools.csharp.v2", "миграция должна удалять промежуточную C#-версию");
        pyContent.Should().Contain("krnzhnr.ktools.v2", "миграция должна удалять промежуточную версию 2.x");
    }

    /// <summary>
    /// Проверяет, что результат запуска старого деинсталлятора проверяется и пишется в лог:
    /// молчаливый провал Exec/DelTree — причина параллельных копий из issue #44.
    /// </summary>
    [TestMethod]
    public void BuildScript_Migration_UninstallerResult_IsCheckedAndLogged()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("iResultCode <> 0", "код возврата деинсталлятора обязан проверяться");
        pyContent.Should().Contain("/LOG=", "каждый запуск старого деинсталлятора обязан писать лог");
        pyContent.Should().Contain("DelTree(sInstallDir, True, True, True)", "остатки каталога обязаны удаляться");
        pyContent.Should().Contain("DirExists(sInstallDir)", "после удаления обязана проверяться фактическая уборка каталога");
    }

    /// <summary>
    /// Проверяет, что для per-machine остатков запрашивается повышение прав:
    /// тихий Exec из непривилегированного процесса не может снести установку в Program Files.
    /// </summary>
    [TestMethod]
    public void BuildScript_Migration_PerMachineLeftovers_RequestElevationViaRunas()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("IsPerMachineEntryPresent", "миграция должна различать per-machine следы в HKLM");
        pyContent.Should().Contain("ShellExec('runas'", "для per-machine остатков обязана быть попытка запуска с повышением прав");
    }

    /// <summary>
    /// Проверяет шлагбаум PrepareToInstall: неудалённая старая версия блокирует установку
    /// вместо тихой параллельной копии при любом режиме запуска.
    /// </summary>
    [TestMethod]
    public void BuildScript_Migration_OldVersionRemains_PrepareToInstallBlocksSetup()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("function PrepareToInstall(var NeedsRestart: Boolean): String;",
            "миграция обязана выполняться в PrepareToInstall с возможностью блокировки установки");
        pyContent.Should().Contain("RemoveAppIdEverywhere('krnzhnr.ktools.v1')",
            "PrepareToInstall обязан вычищать версию 1.x до старта установки");
        pyContent.Should().Contain("sCurrentModeCopy",
            "PrepareToInstall обязан учитывать неудалённую копию текущего AppId в чужом режиме");
        pyContent.Should().Contain("Установка заблокирована, чтобы не плодить две копии программы",
            "при неудалённой старой версии пользователь обязан видеть явный текст блокировки");
    }

    /// <summary>
    /// Проверяет, что раннее предупреждение о нужде в правах администратора показывается
    /// до старта установки, а не после тихого провала миграции.
    /// </summary>
    [TestMethod]
    public void BuildScript_Migration_ElevationNeeded_InitializeSetupWarnsUser()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("function InitializeSetup: Boolean;",
            "установщик обязан определять InitializeSetup");
        pyContent.Should().Contain("NeedsElevationForMigration",
            "установщик обязан заранее определять нужду в повышении прав для уборки старых версий");
    }

    /// <summary>
    /// Проверяет закреплённые гарантии единственной копии: AppId неизменен,
    /// предыдущий каталог переиспользуется, привилегии осознанно per-user.
    /// </summary>
    [TestMethod]
    public void BuildScript_Setup_SingleCopyGuards_ArePinned()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("AppId=krnzhnr.ktools", "идентификатор приложения зафиксирован: его смена плодит параллельные установки");
        pyContent.Should().Contain("UsePreviousAppDir=yes", "установщик обязан переиспользовать предыдущий каталог вместо создания второго");
        pyContent.Should().NotContain("[Components]", "страница выбора типа установки (полная/выборочная) удалена: ставить нечего выбирать");
        pyContent.Should().NotContain("Components: decoders", "встраиваемые декодеры удалены из установщика: они качаются как зависимость");
        pyContent.Should().Contain("RemoveUninstallEntry('krnzhnr.ktools', HKCU)", "копия текущего AppId в чужом режиме обязана вычищаться при установке для всех");
        pyContent.Should().Contain("RemoveUninstallEntry('krnzhnr.ktools', HKLM)", "копия текущего AppId в чужом режиме обязана вычищаться при установке per-user");
    }
    /// <summary>
    /// Проверяет, что деинсталлятор спрашивает про пользовательские данные отдельным окном (ишью 46):
    /// отметка по умолчанию снята, удаление только по явному согласию.
    /// </summary>
    [TestMethod]
    public void BuildScript_Uninstall_UserDataDialog_IsOptInByDefault()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("function InitializeUninstall: Boolean;",
            "деинсталлятор обязан определять InitializeUninstall для окна выбора");
        pyContent.Should().Contain("CreateCustomForm(",
            "вопрос про данные обязан задаваться отдельным окном: страниц мастера в деинсталляторе нет");
        pyContent.Should().Contain("Удалить пользовательские данные",
            "окно обязано предлагать удаление пользовательских данных короткой подписью");
        pyContent.Should().Contain("DeleteUserDataChecked := False",
            "флаг удаления обязан сбрасываться: по умолчанию данные сохраняются");
        pyContent.Should().Contain("DeleteUserDataCheckBox.Checked := False",
            "чекбокс удаления данных обязан быть снят по умолчанию: проверка по полному имени контрола");
        pyContent.Should().NotContain("Checked := True",
            "чекбокс удаления данных обязан быть снят по умолчанию: включение по умолчанию запрещено");
    }

    /// <summary>
    /// Проверяет, что установщик зафиксирован строго на per-user (ишью 46):
    /// диалог выбора режима убран, установка всегда без прав администратора.
    /// </summary>
    [TestMethod]
    public void BuildScript_InstallMode_PerUserOnly()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("PrivilegesRequired=lowest", "установка обязана всегда идти без прав администратора");
        pyContent.Should().NotContain("PrivilegesRequiredOverridesAllowed", "выбор режима установки запрещён в любом виде: только дефолтный per-user без оверрайдов");
    }

    /// <summary>
    /// Проверяет, что тихий режим никогда не удаляет пользовательские данные (ишью 46):
    /// обновление через RemoveUninstallEntry запускает деинсталлятор с /VERYSILENT.
    /// </summary>
    [TestMethod]
    public void BuildScript_Uninstall_SilentMode_NeverDeletesUserData()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);",
            "деинсталлятор обязан обрабатывать шаг удаления");
        pyContent.Should().Contain("usUninstall",
            "удаление данных обязано выполняться только на шаге usUninstall");
        pyContent.Should().Contain("UninstallSilent()",
            "перед удалением данных обязана стоять проверка тихого режима");
        int silentGateCount = pyContent.Split(new[] { "UninstallSilent" }, StringSplitOptions.None).Length - 1;
        silentGateCount.Should().Be(2,
            "оба silent-гейта обязаны присутствовать: InitializeUninstall и CurUninstallStepChanged; удаление любого одного гейта обязано ронять тест");
        pyContent.Should().Contain("if DeleteUserDataChecked then",
            "удаление данных обязано быть защищено флагом явного согласия");
        pyContent.Should().Contain("DelTree(sUserDataDir, True, True, True)",
            "подтверждённые данные обязаны удаляться целиком");
        pyContent.Should().Contain(@"ExpandConstant('{{localappdata}}\\KTools')",
            "удаляться обязан именно каталог данных %LocalAppData%\\KTools");
    }

    /// <summary>
    /// Проверяет защитный гейт DelTree (ишью 46, инцидент обновления):
    /// каталог, совпавший с целевым {app}, никогда не удаляется.
    /// Сравнение обязано быть нормализованным: без учёта регистра и концевых слэшей.
    /// </summary>
    [TestMethod]
    public void BuildScript_DelTree_TargetDirMatch_SkipsDirectoryRemoval()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("function SameDir", "сравнение каталогов обязано быть вынесено в нормализующую функцию SameDir");
        pyContent.Should().Contain("TrimRightBackslash", "нормализация обязана использовать TrimRightBackslash");
        pyContent.Should().Contain("LowerCase(", "SameDir обязан сравнивать без учёта регистра через LowerCase(");
        pyContent.Should().Contain("Delete(s", "TrimRightBackslash обязан вырезать символы через Delete(S...)");
        pyContent.Should().Contain("TrimRight", "SameDir обязан отбрасывать концевые слэши");
        pyContent.Should().Contain("{app}", "гейт обязан сверяться с целевым каталогом установки {app}");
        pyContent.Should().Contain("SameDir(sInstallDir, ExpandConstant", "гейт обязан стоять перед удалением остатков каталога");
        pyContent.Should().Contain("пропуск DelTree", "пропуск удаления обязан писаться в лог");
        pyContent.Should().Contain("совпадает с целевым каталогом", "в логе обязана быть причина пропуска");
        pyContent.Should().Contain("DelTree(sInstallDir, True, True, True)", "удаление чужих остатков обязано сохраниться для несовпавших каталогов");
    }

    /// <summary>
    /// Проверяет детектор старых ярлыков (ишью 46, инцидент обновления):
    /// имена строго с дефисом K-Tools.lnk во всех трёх местах рабочего стола.
    /// Новые имена KTools.lnk детектор не трогает: их проверяет DesktopIconExists.
    /// </summary>
    [TestMethod]
    public void BuildScript_LegacyDesktopIcon_OldHyphenName_IsDetected()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("function LegacyDesktopIconExists: Boolean;", "обязан быть объявлен детектор старых ярлыков");
        pyContent.Should().Contain(@"{{autodesktop}}\\K-Tools.lnk", "старый ярлык обязан искаться в autodesktop");
        pyContent.Should().Contain(@"{{userdesktop}}\\K-Tools.lnk", "старый ярлык обязан искаться в userdesktop");
        pyContent.Should().Contain(@"{{commondesktop}}\\K-Tools.lnk", "старый ярлык обязан искаться в commondesktop");
        pyContent.Should().Contain("function DesktopIconExists: Boolean;", "проверка новых имён обязана сохраниться отдельно в DesktopIconExists");
    }

    /// <summary>
    /// Проверяет миграцию ярлыка при интерактивном обновлении (ишью 46):
    /// наличие старого ярлыка с дефисом отмечает задачу desktopicon,
    /// и новый ярлык создаётся взамен удаляемого старого.
    /// </summary>
    [TestMethod]
    public void BuildScript_CurPageChanged_LegacyIcon_MarksDesktopTask()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("or LegacyDesktopIconExists", "выбор задачи обязан учитывать старые ярлыки с дефисом");
        pyContent.Should().Contain("WizardSelectTasks('desktopicon')", "при живом ярлыке задача desktopicon обязана отмечаться");
        pyContent.Should().Contain("WizardSelectTasks('!desktopicon')", "при отсутствии ярлыков задача обязана сниматься как раньше");
    }

    /// <summary>
    /// Проверяет защиту от потери ярлыка (ишью 46, регрессия):
    /// старые K-Tools.lnk удаляются только если новый ярлык будет создан
    /// (задача desktopicon выбрана и разрешена) или новый ярлык уже есть (чистка дубля).
    /// Иначе единственный рабочий ярлык сохраняется. Удаляются все три места,
    /// включая commondesktop (вечный stale-триггер). Логика ShouldCreateDesktopIcon не меняется.
    /// </summary>
    [TestMethod]
    public void BuildScript_CurStepChanged_SilentWithoutIcon_KeepsLegacyShortcut()
    {
        // Arrange
        string root = GetRepositoryRoot();
        string pyPath = Path.Combine(root, "build_csharp.py");

        // Act
        string pyContent = File.ReadAllText(pyPath);

        // Assert
        pyContent.Should().Contain("WizardIsTaskSelected('desktopicon')",
            "удаление старых ярлыков обязано учитывать выбор задачи desktopicon");
        pyContent.Should().Contain("ShouldCreateDesktopIcon()",
            "удаление старых ярлыков обязано учитывать разрешение ShouldCreateDesktopIcon");
        pyContent.Should().Contain("or DesktopIconExists()",
            "чистка дубля обязана срабатывать при уже существующем новом ярлыке");
        pyContent.Should().MatchRegex(@"(?s)if\s*\(WizardIsTaskSelected\('desktopicon'\)\s*and\s*ShouldCreateDesktopIcon\(\)\)\s*or\s*DesktopIconExists\(\).*?DeleteFile\(ExpandConstant.*?K-Tools\.lnk",
            "удаление старых ярлыков обязано стоять под составным гейтом создания/наличия замены");
        pyContent.Should().Contain(@"{{autodesktop}}\\K-Tools.lnk", "старый ярлык обязан удаляться из autodesktop");
        pyContent.Should().Contain(@"{{userdesktop}}\\K-Tools.lnk", "старый ярлык обязан удаляться из userdesktop");
        pyContent.Should().Contain(@"{{commondesktop}}\\K-Tools.lnk", "старый ярлык обязан удаляться из commondesktop, иначе останется вечный stale-триггер");
        pyContent.Should().Contain("if IsSilentUpdate and not DesktopIconExists",
            "логика ShouldCreateDesktopIcon обязана остаться без изменений");
    }

}
