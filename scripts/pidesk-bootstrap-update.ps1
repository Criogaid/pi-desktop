param(
    [string]$AgentDir,
    [string]$UpdateWrapper,
    [string]$StatusFile
)

# 查找 node 的顺序与 PiDesk 启动 Pi 会话一致：用户 PATH → 系统 PATH → mise，都没有才用 winget 安装。

function Refresh-ProcessPath {
    $user = [Environment]::GetEnvironmentVariable("Path", "User")
    $machine = [Environment]::GetEnvironmentVariable("Path", "Machine")
    $parts = @($user, $machine) | Where-Object { $_ -and $_.Trim().Length -gt 0 }
    if ($parts.Count -gt 0) {
        $env:PATH = ($parts -join ";")
    }
}

# 返回 PATH 上的 node（更新脚本的子进程也会用它），版本低于 22 时返回 $null。
function Get-ValidNode {
    $cmd = Get-Command "node.exe" -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $cmd -or -not $cmd.Source) { return $null }
    try {
        $ver = (& $cmd.Source -p "process.versions.node" 2>$null).Trim()
        if ($ver -match '^(\d+)\.' -and [int]$Matches[1] -ge 22) {
            return $cmd.Source
        }
    } catch {
    }
    return $null
}

# mise 只在执行过 `mise activate` 的 shell 里把工具加进 PATH；这里执行 `mise env` 得到它在当前目录下的环境。
function Use-MiseEnvironment {
    $mise = Get-Command "mise.exe" -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $mise) { return }
    try {
        & $mise.Source env -s pwsh | Out-String | Invoke-Expression
    } catch {
        Write-Host "执行 mise env 失败：$($_.Exception.Message)" -ForegroundColor Yellow
    }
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

$updater = Join-Path $AgentDir "scripts\update-pi-tools.mjs"
if (-not (Test-Path -LiteralPath $updater -PathType Leaf)) {
    Write-Host ""
    Write-Host "未找到更新脚本：$updater" -ForegroundColor Yellow
    Write-Host "新电脑请先在顶栏点击「配置 ▾ → 导入配置」导入配置压缩包，然后再运行「一键更新」。" -ForegroundColor Yellow
    Complete-UpdateStatus $StatusFile
    & powershell.exe -NoLogo
    exit 1
}

Refresh-ProcessPath
$node = Get-ValidNode

if (-not $node) {
    Use-MiseEnvironment
    $node = Get-ValidNode
}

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

& $node $UpdateWrapper $updater $StatusFile "powershell.exe" "-NoLogo"
exit $LASTEXITCODE
