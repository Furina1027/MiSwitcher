# 一键构建：dotnet test -> dotnet publish -> 复制 exe -> Inno Setup 编译安装包
# 版本号来自 src\Directory.Build.props（唯一来源），这里读出来传给 ISCC
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

# -Raw + -Encoding UTF8：这个文件是 UTF-8 无 BOM，Windows PowerShell 5.1 会按 ANSI 解码，
# 中文注释变成非法字节后 XML 结构会错位（报「开始标记 ProductName 与结束标记 PropertyGroup 不匹配」）
$props = [xml](Get-Content "$root\src\Directory.Build.props" -Raw -Encoding UTF8)
$version = $props.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) { throw 'src\Directory.Build.props 里没读到 Version' }
Write-Host "版本：$version"

# 打包前先跑测试：切换涉及改名/删除/覆盖游戏文件，不能带着失败的测试发安装包
Push-Location "$root\src\MiSwitcher.Tests"
dotnet test -c Release -v minimal
if ($LASTEXITCODE -ne 0) { Pop-Location; exit $LASTEXITCODE }
Pop-Location

Push-Location "$root\src\MiSwitcher"
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
if ($LASTEXITCODE -ne 0) { Pop-Location; exit $LASTEXITCODE }
Pop-Location

New-Item -ItemType Directory -Force "$root\publish" | Out-Null
Copy-Item "$root\src\MiSwitcher\bin\Release\net10.0-windows\win-x64\publish\米家三合一切换器.exe" "$root\publish\" -Force

# Inno Setup 位置：优先 $env:ISCC，其次常见的三处安装路径
$iscc = @(
    $env:ISCC,
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { throw '没找到 Inno Setup，请设置 $env:ISCC 指向 ISCC.exe' }
Write-Host "ISCC：$iscc"
& $iscc "/DMyAppVersion=$version" "$root\installer.iss"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host ''
Write-Host "安装包输出：$root\安装包  (MiSwitcher-Setup-$version.exe)"
