param(
    [string]$AgentDir,
    [string]$UpdateWrapper,
    [string]$StatusFile
)

function Refresh-ProcessPath {
    $machine = [Environment]::GetEnvironmentVariable("Path", "Machine")
    $user = [Environment]::GetEnvironmentVariable("Path", "User")
    $parts = @($machine, $user) | Where-Object { $_ -and $_.Trim().Length -gt 0 }
    if ($parts.Count -gt 0) {
        $env:PATH = ($parts -join ";")
    }
}

function Get-ValidNode {
    $candidates = New-Object System.Collections.Generic.List[string]
    $cmd = Get-Command "node.exe" -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd -and $cmd.Source) { $candidates.Add($cmd.Source) }
    $defaultNode = Join-Path $env:ProgramFiles "nodejs\node.exe"
    if (Test-Path -LiteralPath $defaultNode -PathType Leaf) { $candidates.Add($defaultNode) }

    foreach ($exe in ($candidates | Select-Object -Unique)) {
        try {
            $ver = (& $exe -p "process.versions.node" 2>$null).Trim()
            if ($ver -match '^(\d+)\.') {
                $major = [int]$Matches[1]
                if ($major -ge 22) {
                    return $exe
                }
            }
        } catch {
        }
    }
    return $null
}

function Complete-UpdateStatus([string]$Path) {
    if (-not $Path) { return }
    try {
        $dir = Split-Path -Parent $Path
        if ($dir) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        [IO.File]::WriteAllText($Path, '{"workingSince":null}')
    } catch {
        Write-Host "无法写入状态文件：$($_.Exception.Message)" -ForegroundColor Yellow
    }
}

Refresh-ProcessPath
$node = Get-ValidNode

if (-not $node) {
    Write-Host "未检测到 Node.js 22+（LTS），正在尝试通过 winget 安装 OpenJS.NodeJS.LTS…" -ForegroundColor Yellow
    $winget = Get-Command "winget.exe" -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($winget) {
        & $winget.Source install -e --id OpenJS.NodeJS.LTS --accept-source-agreements --accept-package-agreements
        Refresh-ProcessPath
        $node = Get-ValidNode
    }
}

if (-not $node) {
    Write-Host ""
    Write-Host "缺少 Node.js 22+（LTS），无法继续安装或更新 Pi 工具。" -ForegroundColor Red
    Write-Host "请下载并安装最新 Node.js LTS 后重新点击「一键更新」：https://nodejs.org/" -ForegroundColor Yellow
    Complete-UpdateStatus $StatusFile
    & powershell.exe -NoLogo
    exit 1
}

$updater = Join-Path $AgentDir "scripts\update-pi-tools.mjs"
if (-not (Test-Path -LiteralPath $updater -PathType Leaf)) {
    Write-Host ""
    Write-Host "未找到更新脚本：$updater" -ForegroundColor Yellow
    Write-Host "新电脑请先在顶栏点击「配置 ▾ → 导入配置」导入配置压缩包，然后再运行「一键更新」。" -ForegroundColor Yellow
    Complete-UpdateStatus $StatusFile
    & powershell.exe -NoLogo
    exit 1
}

& $node $UpdateWrapper $updater $StatusFile "powershell.exe" "-NoLogo"
exit $LASTEXITCODE
