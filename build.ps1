# ClaudeNotify 编译脚本
# 使用 Windows 自带的 .NET Framework 编译器，无需安装 .NET SDK。
$ErrorActionPreference = 'Stop'

$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    $csc = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path $csc)) {
    throw '找不到 csc.exe，请确认 .NET Framework 已安装。'
}

$source = Join-Path $dir 'ClaudeNotify.cs'
$output = Join-Path $dir 'ClaudeNotify.exe'

# System.Speech 不在 Framework 目录，需用 Reference Assemblies 路径
$speech = 'C:\Program Files\Reference Assemblies\Microsoft\Framework\v3.0\System.Speech.dll'
if (-not (Test-Path $speech)) {
    $speech = 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\v3.0\System.Speech.dll'
}
if (-not (Test-Path $speech)) {
    throw '找不到 System.Speech.dll'
}

& $csc -nologo -target:winexe -optimize+ -out:"$output" `
    -r:System.dll `
    -r:System.Core.dll `
    -r:System.Drawing.dll `
    -r:System.Windows.Forms.dll `
    -r:"$speech" `
    -r:System.Web.Extensions.dll `
    "$source"

if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码 $LASTEXITCODE"
}

Write-Host "编译成功: $output"
