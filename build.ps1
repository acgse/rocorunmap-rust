# build.ps1 —— 编译 PAOTU.exe（系统自带 .NET Framework 4.x，无需装 VS）
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc  = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "找不到 csc.exe，请确认系统已安装 .NET Framework 4.x" }

# 源码必须是带 BOM 的 UTF-8，否则中文会乱码
$src = Join-Path $root "paotu.cs"
$bytes = [System.IO.File]::ReadAllBytes($src)
if (-not ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)) {
    $text = [System.IO.File]::ReadAllText($src, [System.Text.Encoding]::UTF8)
    [System.IO.File]::WriteAllText($src, $text, (New-Object System.Text.UTF8Encoding($true)))
}

$out = Join-Path $root "PAOTU.exe"
$manifest = Join-Path $root "app.manifest"
$route = Join-Path $root "route11.txt"
& $csc /nologo /optimize+ /target:exe /platform:x64 /codepage:65001 "/win32manifest:$manifest" "/resource:$route,route11.txt" "/out:$out" $src
if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }

$size = [math]::Round((Get-Item $out).Length / 1KB, 1)
Write-Host ""
Write-Host "编译完成：$out （$size KB）"
Write-Host "用法：PAOTU.exe [--uid 2550978] [--窗口 197652]"
