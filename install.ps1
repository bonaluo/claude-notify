# ClaudeNotify 安装脚本
# 编译仓库中的源码，并把 exe、策略文件、README 安装到 ~/.claude/scripts/claude-notify。
# 默认保留已安装目录中的 config.json（当前策略）和 logs；自动迁移旧版 current.txt 与旧安装目录的日志。
param(
    [string]$InstallDir = "$env:USERPROFILE\.claude\scripts\claude-notify",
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

# 从旧安装目录迁移策略与日志
$legacyDir = Join-Path $env:USERPROFILE '.claude\claude-notify'
if ((Test-Path $legacyDir) -and ($legacyDir -ne $InstallDir)) {
    $newConfig = Join-Path $InstallDir 'config.json'
    $oldCurrent = Join-Path $legacyDir 'current.txt'
    if ((-not (Test-Path $newConfig)) -and (Test-Path $oldCurrent)) {
        $name = (Get-Content -Raw -Encoding UTF8 $oldCurrent).Trim()
        if ($name) {
            $json = "{`n  `"profile`": `"$name`"`n}`n"
            [System.IO.File]::WriteAllText($newConfig, $json, (New-Object System.Text.UTF8Encoding($false)))
            Write-Host "已从旧目录迁移策略: $name"
        }
    }
    $oldLogs = Join-Path $legacyDir 'logs'
    if (Test-Path $oldLogs) {
        Copy-Item (Join-Path $oldLogs '*.log') (Join-Path $InstallDir 'logs') -Force -ErrorAction SilentlyContinue
    }
    Write-Host "检测到旧安装目录: $legacyDir（确认新版本正常后可手动删除）"
}

Copy-Item (Join-Path $repo 'ClaudeNotify.exe') (Join-Path $InstallDir 'ClaudeNotify.exe') -Force
Copy-Item (Join-Path $repo 'profiles\*.json') (Join-Path $InstallDir 'profiles') -Force
Copy-Item (Join-Path $repo 'README.md') (Join-Path $InstallDir 'README.md') -Force

$configPath = Join-Path $InstallDir 'config.json'
if (-not (Test-Path $configPath) -or $ResetProfile) {
    Copy-Item (Join-Path $repo 'config.json.example') $configPath -Force
    Write-Host 'config.json 已设为默认策略: standard'
} else {
    $profile = 'unknown'
    try {
        $profile = (Get-Content -Raw -Encoding UTF8 $configPath | ConvertFrom-Json).profile
    } catch { }
    Write-Host "保留现有策略: $profile"
}

Write-Host ''
Write-Host "安装完成: $InstallDir"
Write-Host '可运行以下命令验证:'
Write-Host "  & '$InstallDir\ClaudeNotify.exe' --status"
Write-Host '提示: hooks 配置位于 ~\.claude\settings.json，修改后需新开会话生效。'
