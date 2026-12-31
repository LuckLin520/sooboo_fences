param(
    [string]$Version = "",
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

# 1) Determine version
if (-not $Version) {
    # try From publish exe if exists
    $exe = Join-Path $root "publish\app\SoobooFences.exe"
    if (Test-Path $exe) {
        try { $Version = (Get-Item $exe).VersionInfo.FileVersion } catch {}
    }
    if (-not $Version -or $Version -eq "0.0.0.0") {
        # try AppConfig.cs AppVersion (单一真相源)
        $appConfig = Join-Path $root "Services\AppConfig.cs"
        if (Test-Path $appConfig) {
            $m2 = Select-String -Path $appConfig -Pattern 'AppVersion\s*=\s*"(.*)"' | Select-Object -First 1
            if ($m2) { $Version = $m2.Matches[0].Groups[1].Value.Trim().TrimStart('v','V') }
        }
    }
    if (-not $Version -or $Version -eq "0.0.0.0") {
        # try csproj <Version>
        $csproj = Join-Path $root "SoobooFences.csproj"
        if (Test-Path $csproj) {
            $m = Select-String -Path $csproj -Pattern "<Version>(.*)</Version>" | Select-Object -First 1
            if ($m) { $Version = $m.Matches[0].Groups[1].Value.Trim() }
        }
    }
    if (-not $Version) { $Version = "1.0.0" }
}
$Version = $Version.Trim()
Write-Host "Version: $Version" -ForegroundColor Cyan

# 2) Publish self-contained directory
# 非单文件：目录版才能对主程序集 SoobooFences.dll 做 Obfuscar 混淆（单文件 bundle 内嵌 IL 无法后处理）
$publishDir = Join-Path $root "publish\app"
Write-Host "Publishing to $publishDir ..." -ForegroundColor Cyan
dotnet publish -c $Configuration -r $Runtime --self-contained true -o $publishDir

$exePath = Join-Path $publishDir "SoobooFences.exe"
if (-not (Test-Path $exePath)) { throw "Publish failed, not found: $exePath" }
$dllPath = Join-Path $publishDir "SoobooFences.dll"
if (-not (Test-Path $dllPath)) { throw "Publish failed, not found: $dllPath" }
Write-Host "Publish ok: $publishDir ($([math]::Round(((Get-ChildItem $publishDir -Recurse | Measure-Object Length -Sum).Sum)/1MB,1)) MB)" -ForegroundColor Green

# 2.1) Obfuscar 混淆主程序集
# 策略：KeepPublicApi=true 保留全部公共成员（WPF/BAML 绑定字符串、x:Type、JsonSerializer 驼峰序列化
# 都依赖公共属性名，重命名即崩）；HidePrivateApi=true 重命名私有成员；HideStrings=true 字符串加密
# （保护 CryptoService 的 RSA 公钥等常量）。混淆产物回写 publish\app 后再打包。
$obfCmd = Get-Command obfuscar.console -ErrorAction SilentlyContinue
if ($obfCmd) {
    $obfOut = Join-Path $root "publish\obf"
    if (Test-Path $obfOut) { Remove-Item $obfOut -Recurse -Force }
    $cfg = Join-Path $env:TEMP "obfuscar.SoobooFences.xml"
    # 绝对路径写入配置（新版 Obfuscar 将拒绝相对路径与环境变量展开）
    $xml = @"
<?xml version='1.0'?>
<Obfuscator>
  <Var name="InPath" value="$publishDir" />
  <Var name="OutPath" value="$obfOut" />
  <Var name="KeepPublicApi" value="true" />
  <Var name="HidePrivateApi" value="true" />
  <Var name="HideStrings" value="true" />
  <Var name="UseUnicodeNames" value="true" />
  <Module file="$dllPath" />
</Obfuscator>
"@
    Set-Content -Path $cfg -Value $xml -Encoding UTF8
    Write-Host "Obfuscating SoobooFences.dll ..." -ForegroundColor Cyan
    & $obfCmd.Source $cfg
    if ($LASTEXITCODE -ne 0) { throw "Obfuscar failed with code $LASTEXITCODE" }
    Copy-Item (Join-Path $obfOut "SoobooFences.dll") $publishDir -Force
    # pdb 与混淆后的 dll 不匹配，删除避免误导调试
    Remove-Item (Join-Path $publishDir "SoobooFences.pdb") -Force -ErrorAction SilentlyContinue
    Remove-Item $cfg -Force -ErrorAction SilentlyContinue
    Write-Host "Obfuscated: SoobooFences.dll (map: publish\obf\*.txt)" -ForegroundColor Green
} else {
    Write-Host "Obfuscar.console not found, shipping UNOBFUSCATED build!" -ForegroundColor Yellow
    Write-Host "Install: dotnet tool install --global Obfuscar.GlobalTool" -ForegroundColor Yellow
}

# 2.2) 清理发布残留：仅保留简体中文卫星资源（runtimes 为本机资源业务目录，必须保留）。
# dotnet publish 不清理输出目录，历史产出的 de/fr/ja… 不删会继续被打进安装包；
# csproj 的 SatelliteResourceLanguages 已阻止新产出，这里删的是旧残留。
# 注意白名单里没有 Assets：输出目录下的空 Assets 是历史残留（图标走程序集内嵌，从不复制到输出），删掉。
# official_web（本地付费墙页）仅 Debug 联调复制（见 csproj 条件），Release 打包一律删除。
$keepDirs = @("zh-Hans", "runtimes")
$removedBytes = 0
Get-ChildItem $publishDir -Directory | Where-Object { $keepDirs -notcontains $_.Name } | ForEach-Object {
    $removedBytes += (($_.GetFiles("*", [System.IO.SearchOption]::AllDirectories) | Measure-Object Length -Sum).Sum)
    Remove-Item $_.FullName -Recurse -Force
}
if ($removedBytes -gt 0) {
    Write-Host ("Removed stale language dirs: {0} MB" -f [math]::Round($removedBytes/1MB,1)) -ForegroundColor Green
}

# 2.5) 提取图标步骤已移除：安装包图标直接引用 Assets\icon.ico（完整多尺寸帧）。
# 此前用 ExtractAssociatedIcon 从 exe 提取，只有 32x32 单帧，导致安装包图标与应用不一致。

# 3) Find ISCC
$iscc = $null
$candidates = @(
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
)
foreach ($c in $candidates) { if (Test-Path $c) { $iscc = $c; break } }
if (-not $iscc) {
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}
if (-not $iscc) {
    Write-Host "Inno Setup 6 not found. Download: https://jrsoftware.org/isdl.php" -ForegroundColor Yellow
    Write-Host "Install then re-run: installer\build.ps1" -ForegroundColor Yellow
    exit 1
}
Write-Host "ISCC: $iscc" -ForegroundColor Cyan

# 4) Compile installer
$iss = Join-Path $root "installer\SoobooFences.iss"
$outputDir = Join-Path $root "installer\output"
New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
Write-Host "Compiling installer ..." -ForegroundColor Cyan
& $iscc $iss /DAppVersion=$Version
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with code $LASTEXITCODE" }

$setup = Join-Path $outputDir "SooBooFences-Setup-$Version.exe"
if (Test-Path $setup) {
    Write-Host "Installer: $setup ($([math]::Round((Get-Item $setup).Length/1MB,1)) MB)" -ForegroundColor Green
} else {
    Write-Host "Installer built to $outputDir" -ForegroundColor Green
    Get-ChildItem $outputDir | Format-Table Name, Length
}
