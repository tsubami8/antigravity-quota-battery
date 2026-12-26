$ErrorActionPreference = 'Stop'

Write-Host "=== Antigravity 额度电池 卸载 ===" -ForegroundColor Cyan

$targetDir = Join-Path $env:USERPROFILE ".gemini\config\plugins\antigravity-quota-battery"
$configDir = Join-Path $env:APPDATA "AntigravityQuotaBattery"

Write-Host "正在停止运行中的进程..."
Get-Process AntigravityQuotaBattery -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300

if (Test-Path $targetDir) {
    Remove-Item -Path $targetDir -Recurse -Force
    Write-Host "已移除插件目录：$targetDir" -ForegroundColor Green
} else {
    Write-Host "未找到已安装的插件目录。"
}

if (Test-Path $configDir) {
    $ans = Read-Host "是否同时删除本地偏好配置（$configDir）？(y/N)"
    if ($ans -match '^[Yy]') {
        Remove-Item -Path $configDir -Recurse -Force
        Write-Host "已删除本地配置。"
    }
}

Write-Host ""
Write-Host "卸载完成。" -ForegroundColor Green
Read-Host "按回车键退出"
