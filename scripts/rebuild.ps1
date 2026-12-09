param([int]$CallerPid = 0)

$ErrorActionPreference = "Stop"
$desktop = Split-Path -Parent $PSScriptRoot
$project = Join-Path $desktop "PiDesk.csproj"
$output = Join-Path $desktop "out"
$exe = Join-Path $output "PiDesk.exe"
$handoff = Join-Path $env:LOCALAPPDATA "PiDesk\rebuild"
$stagingRoot = Join-Path $desktop "obj\rebuild\staging"
$transaction = [Guid]::NewGuid().ToString("N")
$staged = Join-Path $stagingRoot "publish-$transaction"
$backup = Join-Path $desktop "obj\rebuild\backup-$transaction"
$log = Join-Path $handoff "build.log"
$mutex = [Threading.Mutex]::new($false, "Local\PiDesk.Rebuild")
$locked = $false
$old = $null
$request = $null
$restore = $null
$failurePath = $null
$failure = $null
$oldClosed = $false
$previousMoved = $false
$newMoved = $false
$exitCode = 0

function Open-PublishedPanel([string]$Program) {
    $start = [Diagnostics.ProcessStartInfo]::new($Program)
    $start.WorkingDirectory = Split-Path -Parent $Program
    if ($restore -and (Test-Path -LiteralPath $restore -PathType Leaf)) {
        $start.Arguments = '--restore-rebuild "' + $restore + '"'
    }
    $process = [Diagnostics.Process]::Start($start)
    if (-not $process) { throw "无法打开 $Program" }
    $process.Dispose()
}

function Get-PublishedPanels {
    Get-Process PiDesk -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }
}

try {
    if ($CallerPid) {
        $old = Get-Process -Id $CallerPid -ErrorAction Stop
        if ($old.ProcessName -ne "PiDesk" -or -not $old.Path) { throw "找不到发起重开的 PiDesk 面板。" }
        $failurePath = Join-Path $handoff "$($old.Id)-$($old.StartTime.ToUniversalTime().Ticks).error"
        New-Item -ItemType Directory -Path $handoff -Force | Out-Null
        [IO.File]::Delete($failurePath)
    }

    try { $locked = $mutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw "已经有一个 PiDesk 发布任务在运行。" }

    if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
        throw "找不到 $project。请在 PiDesk 源码目录运行 rebuild.cmd。"
    }
    Set-Location -LiteralPath $desktop
    [Environment]::CurrentDirectory = $desktop
    $running = @(Get-PublishedPanels)
    if (-not $old) {
        if ($running.Count -gt 1) { throw "开了多个 PiDesk 面板。请只保留要重开的一个。" }
        if ($running.Count -eq 1) { $old = $running[0] }
    } elseif (@($running | Where-Object { $_.Id -ne $old.Id }).Count) {
        throw "另一个 PiDesk 正在使用发布目录。请关掉它再编译重开。"
    }
    $oldPath = if ($old) { $old.Path } else { $null }

    New-Item -ItemType Directory -Path $stagingRoot, $handoff -Force | Out-Null
    Write-Host "正在编译 PiDesk…"
    $dotnet = (Get-Command dotnet.exe -CommandType Application).Source
    $ErrorActionPreference = "Continue"
    try {
        & $dotnet publish $project -c Release -o $staged --nologo *> $log
        $buildExit = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = "Stop"
    }
    if ($buildExit -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $staged "PiDesk.exe") -PathType Leaf)) {
        throw "编译失败（退出码 $buildExit）。日志位于 $log"
    }

    $oldPid = if ($old) { $old.Id } else { 0 }
    if (@(Get-PublishedPanels | Where-Object { $_.Id -ne $oldPid }).Count) {
        throw "另一个 PiDesk 正在使用发布目录。请关掉它再编译重开。"
    }

    if ($old -and -not $old.HasExited) {
        $stem = "$($old.Id)-$($old.StartTime.ToUniversalTime().Ticks)"
        $request = Join-Path $handoff "$stem.request"
        $restore = Join-Path $handoff "$stem.json"
        [IO.File]::WriteAllText($request, "")
        Write-Host "正在关闭旧面板…"
        if (-not $old.CloseMainWindow() -or -not $old.WaitForExit(15000)) {
            throw "旧面板还开着。请确认已处理面板上的提示，再重试。"
        }
        $oldClosed = $true
    }

    if (Test-Path -LiteralPath $output) {
        New-Item -ItemType Directory -Path (Split-Path -Parent $backup) -Force | Out-Null
        [IO.Directory]::Move($output, $backup)
        $previousMoved = $true
    }
    [IO.Directory]::Move($staged, $output)
    $newMoved = $true
    Open-PublishedPanel $exe
    if ($previousMoved -and (Test-Path -LiteralPath $backup)) {
        Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue
    }
} catch {
    $exitCode = 1
    $failure = $_.Exception.Message
    try {
        if ($newMoved) { [IO.Directory]::Move($output, $staged) }
        if ($previousMoved) { [IO.Directory]::Move($backup, $output) }
        if ($oldClosed -and $oldPath -and (Test-Path -LiteralPath $oldPath -PathType Leaf)) {
            Open-PublishedPanel $oldPath
        }
    } catch {
        $failure += "`n恢复旧版失败。旧版备份路径为 $backup。$($_.Exception.Message)"
    }
    if ($failurePath) { [IO.File]::WriteAllText($failurePath, $failure) }
} finally {
    if ($request -and (Test-Path -LiteralPath $request)) { [IO.File]::Delete($request) }
    if (-not $newMoved -and $staged -and (Test-Path -LiteralPath $staged)) {
        Remove-Item -LiteralPath $staged -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($old) { $old.Dispose() }
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}

if ($failure) {
    Write-Host $failure -ForegroundColor Red
    if ($oldClosed -and $CallerPid) {
        Add-Type -AssemblyName System.Windows.Forms
        [System.Windows.Forms.MessageBox]::Show($failure, "PiDesk 编译并重开失败") | Out-Null
    }
}

exit $exitCode
