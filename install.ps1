# ClaudeNotify 安装脚本
# 编译仓库中的源码，并把 exe、策略文件、README 安装到全局 Claude 配置目录。
# 默认保留已安装目录中的 current.txt（当前策略）和 logs。
param(
    [string]$InstallDir = "$env:USERPROFILE\.claude\claude-notify",
    [switch]$ResetProfile,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $MyInvocation.MyCommand.Path

if (-not $NoBuild) {
    & (Join-Path $repo 'build.ps1')
    if ($LASTEXITCODE -ne 0) { throw '构建失败' }
}

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $InstallDir 'profiles') | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $InstallDir 'logs') | Out-Null

Copy-Item (Join-Path $repo 'ClaudeNotify.exe') (Join-Path $InstallDir 'ClaudeNotify.exe') -Force
Copy-Item (Join-Path $repo 'profiles\*.json') (Join-Path $InstallDir 'profiles') -Force
Copy-Item (Join-Path $repo 'README.md') (Join-Path $InstallDir 'README.md') -Force

$currentPath = Join-Path $InstallDir 'current.txt'
if (-not (Test-Path $currentPath) -or $ResetProfile) {
    Copy-Item (Join-Path $repo 'current.txt.example') $currentPath -Force
    Write-Host 'current.txt 已设为默认策略: standard'
} else {
    Write-Host "保留现有策略: $((Get-Content -Raw $currentPath).Trim())"
}

Write-Host ''
Write-Host "安装完成: $InstallDir"
Write-Host '可运行以下命令验证:'
Write-Host "  & '$InstallDir\ClaudeNotify.exe' --status"
Write-Host '提示: hooks 配置位于 ~\.claude\settings.json，修改后需新开会话生效。'
