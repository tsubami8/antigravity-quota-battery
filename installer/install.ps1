$ErrorActionPreference = 'Stop'

Write-Host "=== Antigravity 额度电池 一键安装 ===" -ForegroundColor Cyan

$pluginSrc = Join-Path $PSScriptRoot "plugin"
if (-not (Test-Path (Join-Path $pluginSrc "plugin.json"))) {
    Write-Host "未找到 plugin 目录，请确认已完整解压压缩包。" -ForegroundColor Red
    Read-Host "按回车键退出"
    exit 1
}

$targetDir = Join-Path $env:USERPROFILE ".gemini\config\plugins\antigravity-quota-battery"
$sidecarDir = Join-Path $targetDir "sidecars\quota-battery"
$exePath = Join-Path $sidecarDir "bin\AntigravityQuotaBattery.exe"

Write-Host "正在停止旧版本进程（如果有）..."
Get-Process AntigravityQuotaBattery -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 400

Write-Host "正在安装到: $targetDir"
New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $targetDir "assets") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $sidecarDir "bin") | Out-Null

Copy-Item -Path (Join-Path $pluginSrc "plugin.json") -Destination (Join-Path $targetDir "plugin.json") -Force
Copy-Item -Path (Join-Path $pluginSrc "assets\*") -Destination (Join-Path $targetDir "assets") -Recurse -Force
Copy-Item -Path (Join-Path $pluginSrc "sidecars\quota-battery\bin\*") -Destination (Join-Path $sidecarDir "bin") -Recurse -Force

$sidecarConfig = [ordered]@{
    display_name   = "额度电池悬浮组件"
    description    = "跟随 Antigravity 窗口显示 5h 与周额度横置电池，随 Antigravity 自动启停。"
    command        = $exePath
    args           = @("--sidecar")
    restart_policy = "on-failure"
}
$sidecarJsonPath = Join-Path $sidecarDir "sidecar.json"
$jsonText = $sidecarConfig | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($sidecarJsonPath, $jsonText, [System.Text.UTF8Encoding]::new($false))

# Check official agy CLI
$agyCandidates = @(
    (Join-Path $env:LOCALAPPDATA "agy\bin\agy.exe"),
    (Join-Path $env:USERPROFILE ".local\bin\agy.exe")
)
$agyCmd = Get-Command agy -ErrorAction SilentlyContinue
if ($agyCmd) { $agyCandidates = @($agyCmd.Source) + $agyCandidates }
$agyPath = $agyCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

if (-not $agyPath) {
    Write-Host ""
    Write-Host "未检测到官方 agy CLI（用于合规查询 5h 与周额度）。" -ForegroundColor Yellow
    $ans = Read-Host "是否现在自动安装官方 agy CLI？(Y/n)"
    if ($ans -eq '' -or $ans -match '^[Yy]') {
        try {
            irm https://antigravity.google/cli/install.ps1 | iex
            $agyPath = $agyCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
        } catch {
            Write-Host "自动安装 agy CLI 失败：$($_.Exception.Message)" -ForegroundColor Yellow
            Write-Host "你也可以稍后在 PowerShell 手动运行：irm https://antigravity.google/cli/install.ps1 | iex"
        }
    }
}

if ($agyPath) {
    Write-Host "正在校验插件结构..."
    & $agyPath plugin validate --strict $targetDir
}

Write-Host ""
Write-Host "安装完成！" -ForegroundColor Green
Write-Host "1. 请重启一次 Antigravity App，插件会自动随软件启动和退出。"
Write-Host "2. 也可以在 Antigravity 左侧「插件 -> 已安装」中随时启用/禁用。"
Write-Host "3. 点击电池打开详情卡片，底栏可切换「默认位置 / 锁定位置 / 5h·周标签 / 深浅色」。"
Write-Host ""
Read-Host "按回车键退出"
