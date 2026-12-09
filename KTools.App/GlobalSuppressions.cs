using System.Diagnostics.CodeAnalysis;

// P/Invoke из auto-initializer WinAppSDK: файл приходит NuGet-пакетом
// Microsoft.WindowsAppSDK.Foundation (include/UndockedRegFreeWinRT-AutoInitializer.cs)
// и не редактируется. Microsoft.WindowsAppRuntime.dll ищется рядом с приложением,
// а не в System32, поэтому [DefaultDllImportSearchPaths(System32)] там был бы неверен.
// Все собственные P/Invoke проекта атрибутом помечены — CA5392 остаётся включённым.
[assembly: SuppressMessage(
    "Interoperability",
    "CA5392:Use DefaultDllImportSearchPaths attribute for P/Invokes",
    Justification = "Сторонний auto-initializer WinAppSDK; DLL загружается из каталога приложения.",
    Scope = "member",
    Target = "~M:Microsoft.Windows.Foundation.UndockedRegFreeWinRTCS.NativeMethods.WindowsAppRuntime_EnsureIsLoaded")]
