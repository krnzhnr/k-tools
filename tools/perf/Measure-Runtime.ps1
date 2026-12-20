#Requires -Version 5.1
<#
.SYNOPSIS
    Замер ресурсов процесса KTools за время работы: CPU, RAM, потоки, дескрипторы,
    момент появления окна, опционально счетчики System.Runtime через dotnet-counters.
.DESCRIPTION
    Запускает указанный exe с аргументами (по умолчанию — установленный KTools.App
    или свежая Release-сборка из bin), предварительно корректно закрывая предыдущий
    экземпляр (приложение односинглтонное). Пока процесс жив и не истек таймаут,
    с шагом SampleMs снимает Get-Process: TotalProcessorTime, WorkingSet64,
    PrivateMemorySize64, Threads.Count, HandleCount; фиксирует пики и момент
    появления MainWindowHandle. По завершении или таймауте закрывает процесс
    (CloseMainWindow → при необходимости Stop-Process -Force).
    Результат в OutDir: CSV выборки runtime-<stamp>.csv и JSON сводки
    runtime-<stamp>.json.
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools/perf/Measure-Runtime.ps1 -Arguments "--selftest --selftest-out=C:\temp\r.json"
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools/perf/Measure-Runtime.ps1 -ExePath "C:\Program Files\KTools\KTools.App.exe" -TimeoutSec 60 -SampleMs 200 -CollectCounters
#>
[CmdletBinding()]
param(
    [string]$ExePath = "",
    [string]$Arguments = "",
    [ValidateRange(1, 36000)]
    [int]$TimeoutSec = 120,
    [ValidateRange(10, 60000)]
    [int]$SampleMs = 200,
    [switch]$CollectCounters,
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"

function Resolve-AppExe {
    param([string]$Hint)
    if ($Hint -ne "" -and (Test-Path -LiteralPath $Hint)) { return $Hint }
    foreach ($candidate in @(
        "$env:ProgramFiles\KTools\KTools.App.exe",
        "${env:ProgramFiles(x86)}\KTools\KTools.App.exe")) {
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    $repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
    $found = Get-ChildItem -LiteralPath (Join-Path $repoRoot "KTools.App\bin") -Recurse -Filter "KTools.App.exe" -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match "Release" } |
        Sort-Object @{ Expression = { if ($_.FullName -match "publish") { 0 } else { 1 } }; Descending = $false }, @{ Expression = "LastWriteTime"; Descending = $true } |
        Select-Object -First 1
    if ($null -ne $found) { return $found.FullName }
    throw "Исполняемый файл KTools.App.exe не найден. Укажите -ExePath."
}

function Stop-AppInstance {
    # Закрытие предыдущего экземпляра до старта нового: приложение односинглтонное,
    # поэтому второй процесс без закрытия лишь передал бы аргументы первому.
    $procs = Get-Process -Name "KTools.App" -ErrorAction SilentlyContinue
    foreach ($proc in $procs) {
        try { $null = $proc.CloseMainWindow() } catch { }
    }
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        $left = Get-Process -Name "KTools.App" -ErrorAction SilentlyContinue
        if ($null -eq $left) { return }
        Start-Sleep -Milliseconds 300
    }
    $left = Get-Process -Name "KTools.App" -ErrorAction SilentlyContinue
    foreach ($proc in $left) {
        try { Stop-Process -InputObject $proc -Force } catch { }
    }
    Start-Sleep -Seconds 2
}

function Wait-ProcessExit {
    param([System.Diagnostics.Process]$Process, [int]$BudgetMs)
    $deadline = (Get-Date).AddMilliseconds($BudgetMs)
    while ((Get-Date) -lt $deadline) {
        try {
            if ($Process.HasExited) { return }
        } catch {
            return
        }
        Start-Sleep -Milliseconds 150
    }
}

$exe = Resolve-AppExe -Hint $ExePath
if ($OutDir -eq "") { $OutDir = Join-Path $PSScriptRoot "results" }
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
Write-Host "EXE: $exe"
if ($Arguments -ne "") { Write-Host ("Аргументы: {0}" -f $Arguments) }

Stop-AppInstance

$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
if ($Arguments -ne "") {
    $proc = Start-Process -FilePath $exe -ArgumentList $Arguments -PassThru
} else {
    $proc = Start-Process -FilePath $exe -PassThru
}
$appPid = $proc.Id

# Параллельный сбор счетчиков System.Runtime (GC, JIT, исключения и т.д.).
# Разбор CSV не выполняется — это сырой профиль для ручного разбора.
$countersCsv = $null
$countersProc = $null
$countersPath = $null
if ($CollectCounters) {
    $countersCmd = Get-Command "dotnet-counters" -ErrorAction SilentlyContinue
    if ($null -eq $countersCmd) {
        Write-Warning "dotnet-counters не найден (установка: dotnet tool install -g dotnet-counters) — счетчики не собираются."
    } else {
        $countersPath = Join-Path $OutDir "runtime-$stamp-counters.csv"
        # dotnet-counters принимает --duration только в формате TimeSpan (hh:mm:ss),
        # суффикс вида "120s" отвергается парсером аргументов.
        $durationText = ([TimeSpan]::FromSeconds($TimeoutSec)).ToString("hh\:mm\:ss")
        $counterArgs = 'collect -p {0} --counters System.Runtime --format csv -o "{1}" --duration {2}' -f $appPid, $countersPath, $durationText
        try {
            $countersProc = Start-Process -FilePath $countersCmd.Source -ArgumentList $counterArgs -PassThru -WindowStyle Hidden
        } catch {
            Write-Warning ("Не удалось запустить dotnet-counters: {0}" -f $_.Exception.Message)
            $countersProc = $null
            $countersPath = $null
        }
    }
}

$rows = @()
$peakWorkingSetMb = 0.0
$peakPrivateMb = 0.0
$peakThreads = 0
$peakHandles = 0
$lastCpuSeconds = 0.0
$windowSeconds = $null
$exitDetected = $false

while ($true) {
    $alive = $true
    try { $alive = -not $proc.HasExited } catch { $alive = $false }
    if (-not $alive) { $exitDetected = $true; break }

    $p = Get-Process -Id $appPid -ErrorAction SilentlyContinue
    if ($null -eq $p) { $exitDetected = $true; break }

    $iterStart = $stopwatch.Elapsed.TotalSeconds
    try {
        $cpuSeconds = $p.TotalProcessorTime.TotalSeconds
        $workingSetMb = $p.WorkingSet64 / 1MB
        $privateMb = $p.PrivateMemorySize64 / 1MB
        $threads = $p.Threads.Count
        $handles = $p.HandleCount

        $rows += [pscustomobject]@{
            TimestampSec  = [math]::Round($iterStart, 3)
            CpuSeconds    = [math]::Round($cpuSeconds, 3)
            WorkingSetMb  = [math]::Round($workingSetMb, 1)
            PrivateMb     = [math]::Round($privateMb, 1)
            Threads       = $threads
            Handles       = $handles
        }

        $lastCpuSeconds = $cpuSeconds
        if ($workingSetMb -gt $peakWorkingSetMb) { $peakWorkingSetMb = $workingSetMb }
        if ($privateMb -gt $peakPrivateMb) { $peakPrivateMb = $privateMb }
        if ($threads -gt $peakThreads) { $peakThreads = $threads }
        if ($handles -gt $peakHandles) { $peakHandles = $handles }
        if ($null -eq $windowSeconds -and $p.MainWindowHandle -ne 0) {
            $windowSeconds = [math]::Round($iterStart, 3)
        }
    } catch { }

    if ($stopwatch.Elapsed.TotalSeconds -ge $TimeoutSec) { break }

    # Досыпаем остаток шага за вычетом времени самого опроса.
    $spentMs = ($stopwatch.Elapsed.TotalSeconds - $iterStart) * 1000.0
    $remainMs = $SampleMs - $spentMs
    if ($remainMs -gt 0) { Start-Sleep -Milliseconds ([int][math]::Round($remainMs)) }
}

$stopwatch.Stop()
$wallSeconds = $stopwatch.Elapsed.TotalSeconds
$timedOut = -not $exitDetected

# Финальный замер CPU для штатно завершившегося процесса: последний опрос мог
# отстать от момента выхода на долю шага выборки.
if (-not $timedOut) {
    try {
        $finalCpu = $proc.TotalProcessorTime.TotalSeconds
        if ($finalCpu -gt $lastCpuSeconds) { $lastCpuSeconds = $finalCpu }
    } catch { }
    # Уточнение времени жизни процесса по ExitTime/StartTime, если доступны.
    try {
        $preciseWall = ($proc.ExitTime - $proc.StartTime).TotalSeconds
        if ($preciseWall -gt 0) { $wallSeconds = $preciseWall }
    } catch { }
} else {
    # Таймаут: закрываем аккуратно, при отказе — принудительно.
    $closed = $false
    try { $closed = $proc.CloseMainWindow() } catch { }
    if ($closed) { Wait-ProcessExit -Process $proc -BudgetMs 10000 }
    else { Wait-ProcessExit -Process $proc -BudgetMs 500 }
    $stillAlive = $true
    try { $stillAlive = -not $proc.HasExited } catch { $stillAlive = $false }
    if ($stillAlive) {
        try { Stop-Process -Id $appPid -Force } catch { }
        try { [void]$proc.WaitForExit(5000) } catch { }
    }
}

# Счетчики после завершения приложения: dotnet-counters выходит сам, но если
# процесс еще жив — останавливаем принудительно, чтобы CSV успел записаться.
if ($null -ne $countersProc) {
    Wait-ProcessExit -Process $countersProc -BudgetMs 3000
    $countersAlive = $true
    try { $countersAlive = -not $countersProc.HasExited } catch { $countersAlive = $false }
    if ($countersAlive) {
        try { Stop-Process -Id $countersProc.Id -Force } catch { }
        try { [void]$countersProc.WaitForExit(5000) } catch { }
    }
    if (Test-Path -LiteralPath $countersPath) {
        $countersCsv = $countersPath
    } else {
        Write-Warning "Файл счетчиков dotnet-counters не создан: $countersPath"
    }
}

$exitCode = $null
try {
    if ($proc.HasExited) { $exitCode = $proc.ExitCode }
} catch { }

$avgCpuPercent = 0.0
if ($wallSeconds -gt 0) { $avgCpuPercent = $lastCpuSeconds / $wallSeconds * 100.0 }

$wallRounded = [math]::Round($wallSeconds, 3)
$totalCpuRounded = [math]::Round($lastCpuSeconds, 3)
$avgCpuRounded = [math]::Round($avgCpuPercent, 1)
$peakWsRounded = [math]::Round($peakWorkingSetMb, 1)
$peakPrivRounded = [math]::Round($peakPrivateMb, 1)
$windowRounded = $null
if ($null -ne $windowSeconds) { $windowRounded = [math]::Round($windowSeconds, 3) }

$csvPath = Join-Path $OutDir "runtime-$stamp.csv"
$jsonPath = Join-Path $OutDir "runtime-$stamp.json"
# В PowerShell 7 -NoTypeInformation устарел (Warning), в 5.1 — необходим.
$exportArgs = @{ LiteralPath = $csvPath; Encoding = "UTF8" }
if ($PSVersionTable.PSVersion.Major -lt 6) { $exportArgs["NoTypeInformation"] = $true }
$rows | Export-Csv @exportArgs

$summary = [ordered]@{
    Exe                    = $exe
    Arguments              = $Arguments
    ProcessId              = $appPid
    Samples                = $rows.Count
    WallSeconds            = $wallRounded
    WindowSeconds          = $windowRounded
    TotalCpuSeconds        = $totalCpuRounded
    AvgCpuPercentOneCore   = $avgCpuRounded
    PeakWorkingSetMb       = $peakWsRounded
    PeakPrivateMb          = $peakPrivRounded
    PeakThreads            = $peakThreads
    PeakHandles            = $peakHandles
    ExitCode               = $exitCode
    TimedOut               = $timedOut
    CountersCsv            = $countersCsv
}
$summary | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $jsonPath -Encoding UTF8

$windowText = "окно не появилось"
if ($null -ne $windowRounded) { $windowText = "окно {0} с" -f $windowRounded }
$exitText = "нет"
if ($null -ne $exitCode) { $exitText = [string]$exitCode }
$timeoutText = "нет"
if ($timedOut) { $timeoutText = "да" }
Write-Host ("Итог: время {0} с ({1}), выборок {2}" -f $wallRounded, $windowText, $rows.Count)
Write-Host ("CPU: всего {0} с, средняя нагрузка {1}% одного ядра" -f $totalCpuRounded, $avgCpuRounded)
Write-Host ("Пики: RAM(WS) {0} МБ, RAM(Private) {1} МБ, потоков {2}, дескрипторов {3}" -f $peakWsRounded, $peakPrivRounded, $peakThreads, $peakHandles)
Write-Host ("Код выхода: {0}; таймаут: {1}" -f $exitText, $timeoutText)
if ($null -ne $countersCsv) { Write-Host ("Счетчики: {0}" -f $countersCsv) }
Write-Host ("Файлы: {0}, {1}" -f $csvPath, $jsonPath)
