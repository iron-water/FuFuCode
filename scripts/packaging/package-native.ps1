<#
PKG-1 原生安装包渠道（零 Node / 零 Pi 运行时的极简 Setup 构建）。

范围与边界：
  - 发布 App、CLI、FUI、FumoHost 与随包扩展，共享一份 .NET 11 运行时；
  - 不打包 runtime/node、runtime/pi、extensions/fufucode-bridge 与外部代理脚本；
  - 产物：out/FuFuCodeNative.zip + out/FuFuCode-Native-Setup.exe + integrity-native.sha256.json。

设计理由：自有 FUMO 原生内核（纯 C# 实现）是唯一后端，不需要 Node 或外部 agent 运行时。
#>
param(
    [Parameter(Mandatory = $true)][string]$AppVersion,
    [string]$OutName,
    # 打包目标平台。默认 Windows x64；同一源码可用 win-x64 / linux-x64 / osx-arm64 等
    # 分别产出独立安装包，不把其他平台的载荷塞进单一发布。
    [string]$RuntimeIdentifier = 'win-x64',
    [string]$ArtifactsPath,
    # 框架依赖瘦身版：不携带 .NET 运行时，要求目标机已安装 .NET 11 Runtime。
    # 用户已有运行时（开发者/已装 .NET）时优先发这个版本；否则用默认自包含版。
    [switch]$FrameworkDependent
)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if (!$ArtifactsPath) { $ArtifactsPath = Join-Path $root "tmp/artifacts-package-$RuntimeIdentifier" }
$ArtifactsPath = [IO.Path]::GetFullPath($ArtifactsPath)
$isWindowsTarget = $RuntimeIdentifier -like 'win-*'
# 非 Windows 包以 tar.gz 分发（zip 不保留可执行位），顶层目录名就是解压后看到的目录名。
$packageName = if ($isWindowsTarget) { if ($FrameworkDependent) { 'build-native-slim' } else { 'build-native' } }
    else { "fufucode-$RuntimeIdentifier" + $(if ($FrameworkDependent) { '-slim' } else { '' }) }
$packageRoot = Join-Path $root "out/$packageName"
$zipName = if ($FrameworkDependent) { 'FuFuCodeNative-Slim.zip' } else { 'FuFuCodeNative.zip' }
$zipPath = Join-Path $root "out/$zipName"
if ([string]::IsNullOrWhiteSpace($OutName)) {
    $OutName = if ($FrameworkDependent) { 'FuFuCode-Native-Slim-Setup' } else { 'FuFuCode-Native-Setup' }
}
$selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }
# Windows 文件系统不记录 Unix 可执行位，在 Windows 上打出的 Linux 包解压后无法运行。
if (-not $isWindowsTarget -and $IsWindows) { throw "Build $RuntimeIdentifier packages on that platform (for example in WSL)." }

# 发布输出必须落在仓库内，避免误删仓库外目录。
if (-not [IO.Path]::GetFullPath($packageRoot).StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Native package output must stay inside the repository.'
}
if (Test-Path -LiteralPath $packageRoot) { Remove-Item -LiteralPath $packageRoot -Recurse -Force }
New-Item -ItemType Directory -Force $packageRoot | Out-Null

# --- 1. 分层发布：CLI 为最底层并托管唯一共享 .NET 11 运行时（cli/dotnet），FUI 与 FumoHost（Windows 另含 App）独立且共享运行时 ---
# Linux 3.0 交付 CLI + FUI + FumoHost + 随包扩展；桌面 App（Avalonia GUI）在 Linux 3.0 暂时标记不支持，不打入 Linux 包。
$appDir = Join-Path $packageRoot 'app'
$appPayload = if ($isWindowsTarget) { Join-Path $appDir "versions/$AppVersion" } else { $appDir }
$cliDir = Join-Path $packageRoot 'cli'
if ($isWindowsTarget) {
    New-Item -ItemType Directory -Force $appDir, $appPayload, $cliDir | Out-Null
} else {
    New-Item -ItemType Directory -Force $cliDir | Out-Null
}

Write-Host "Publishing FuFuCode.Cli $RuntimeIdentifier (shared-runtime, framework-dependent=$FrameworkDependent)..."
dotnet publish (Join-Path $root 'src/FuFuCode.Cli/FuFuCode.Cli.csproj') -c Release -r $RuntimeIdentifier --artifacts-path $ArtifactsPath --self-contained false "-p:Version=$AppVersion" -o $cliDir
if ($LASTEXITCODE -ne 0) { throw "FuFuCode.Cli publish failed." }

if (-not $FrameworkDependent) {
    & (Join-Path $PSScriptRoot 'copy-shared-runtime.ps1') -Destination (Join-Path $cliDir 'dotnet') -RuntimeIdentifier $RuntimeIdentifier | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Failed to assemble shared .NET runtime under cli/dotnet.' }
}

if ($isWindowsTarget) {
    Write-Host "Publishing FuFuCode.App $RuntimeIdentifier (shared-runtime, decoupled from CLI)..."
    dotnet publish (Join-Path $root 'src/FuFuCode.App/FuFuCode.App.csproj') -c Release -r $RuntimeIdentifier --artifacts-path $ArtifactsPath --self-contained false "-p:Version=$AppVersion" -o $appPayload
    if ($LASTEXITCODE -ne 0) { throw 'FuFuCode.App publish failed.' }
    $publishedAppHost = Join-Path $appPayload 'FuFuCode.App.exe'
    if (Test-Path -LiteralPath $publishedAppHost) { Remove-Item -LiteralPath $publishedAppHost -Force }
} else {
    Write-Host "Skipping FuFuCode.App for $RuntimeIdentifier (desktop GUI temporarily unsupported on Linux 3.0; shipping CLI + FUI + FumoHost)."
}

# 只构建一次标准插件图；本步取默认随包载荷，步骤 7 从同一输出映射取独立分发包。
$pluginMap = Join-Path $ArtifactsPath 'native-plugins.txt'
& (Join-Path $PSScriptRoot 'stage-plugins.ps1') -AppStageDir $packageRoot -BundledOnly -PluginOutputMapFile $pluginMap `
    -Configuration Release -RuntimeIdentifier $RuntimeIdentifier -ArtifactsPath $ArtifactsPath -AppVersion $AppVersion -DisableSourceLink:$false
if ($LASTEXITCODE -ne 0) { throw 'Bundled plugin staging failed.' }

# 平台守卫：非 Windows 的 Avalonia 平台后端按 RID 手工移除，Windows 包不带 X11 / Linux / macOS 后端。
$nonWindowsBackends = @('Avalonia.X11.dll', 'Avalonia.FreeDesktop.dll', 'Avalonia.FreeDesktop.AtSpi.dll',
    'Avalonia.Native.dll', 'Tmds.DBus.Protocol.dll')
if ($RuntimeIdentifier -like 'win-*') {
    foreach ($unused in $nonWindowsBackends) {
        $target = Join-Path $appPayload $unused
        if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force }
    }
}

# Windows 专属入口：原生进程内 hostfxr 宿主（自动解析 cli\dotnet）+ 根目录 GUI 启动器。
if ($RuntimeIdentifier -like 'win-*') {
    & (Join-Path $PSScriptRoot 'build-native-host.ps1') -Role cli -Destination (Join-Path $cliDir 'FuFuCode.Cli.exe') `
        -AppVersion $AppVersion -ProductName 'FuFuCode CLI' -InternalName 'FuFuCode.Cli.exe'
    if ($LASTEXITCODE -ne 0) { throw 'CLI native host build failed.' }
    Copy-Item -LiteralPath (Join-Path $cliDir 'FuFuCode.Cli.exe') -Destination (Join-Path $cliDir 'fufucode.exe') -Force
    # ffc：CLI 短名（与 fufucode.exe 同源同行为），PATH 里敲起来快。
    Copy-Item -LiteralPath (Join-Path $cliDir 'FuFuCode.Cli.exe') -Destination (Join-Path $cliDir 'ffc.exe') -Force

    & (Join-Path $PSScriptRoot 'build-native-host.ps1') -Role app -Destination (Join-Path $appDir 'FuFuCode.App.exe') `
        -AppVersion $AppVersion -ProductName 'FuFuCode' -InternalName 'FuFuCode.App.exe'
    if ($LASTEXITCODE -ne 0) { throw 'App native host build failed.' }
    Set-Content -LiteralPath (Join-Path $appDir 'current.txt') -Value "versions/$AppVersion/FuFuCode.App.dll" -Encoding Ascii

    # 部署根目录 GUI 启动器 FuFuCode.exe：无参起 app\FuFuCode.App.exe、有参转发 cli\FuFuCode.Cli.exe。
    $launcherExe = Join-Path $packageRoot 'FuFuCode.exe'
    & (Join-Path $PSScriptRoot 'build-launcher.ps1') -Destination $launcherExe -AppVersion $AppVersion
    if ($LASTEXITCODE -ne 0) { throw 'FuFuCode launcher build failed.' }
}

# 解耦硬守卫：app/（若存在）不得包含任何 CLI 入口或 coreclr，cli/ 不得混入 App/Avalonia。
if (Test-Path -LiteralPath $appDir) {
    foreach ($forbiddenInApp in @('FuFuCode.Cli.exe', 'FuFuCode.Cli', 'FuFuCode.Cli.dll', 'FuFuCode.Cli.deps.json',
            'FuFuCode.Cli.runtimeconfig.json', 'coreclr.dll', 'libcoreclr.so')) {
        if ((Test-Path -LiteralPath (Join-Path $appDir $forbiddenInApp)) -or
            (Test-Path -LiteralPath (Join-Path $appPayload $forbiddenInApp))) {
            throw "Decoupled app/ must not contain '$forbiddenInApp'."
        }
    }
}
foreach ($forbiddenInCli in @('FuFuCode.App.exe', 'FuFuCode.App', 'FuFuCode.App.dll', 'Avalonia.Base.dll')) {
    if (Test-Path -LiteralPath (Join-Path $cliDir $forbiddenInCli)) {
        throw "Decoupled cli/ must not contain '$forbiddenInCli'."
    }
}

# 共享运行时冒烟：CLI 必须通过 cli/dotnet（非系统 DOTNET_ROOT）正常启动。
$cliProbeData = Join-Path ([IO.Path]::GetTempPath()) ('fufucode-cli-probe-' + [Guid]::NewGuid().ToString('N'))
try {
    $previousData = $env:FUFUCODE_DATA_ROOT
    $previousDotnet = $env:DOTNET_ROOT
    $previousDotnetX64 = $env:DOTNET_ROOT_X64
    $env:FUFUCODE_DATA_ROOT = $cliProbeData
    if (-not $FrameworkDependent) {
        if ($isWindowsTarget) {
            $env:DOTNET_ROOT = 'C:\fufucode-nonexistent-dotnet-probe'
            $env:DOTNET_ROOT_X64 = 'C:\fufucode-nonexistent-dotnet-probe'
        } else {
            $env:DOTNET_ROOT = Join-Path $cliDir 'dotnet'
        }
    }
    $cliExeName = if ($isWindowsTarget) { 'FuFuCode.Cli.exe' } else { 'FuFuCode.Cli' }
    $cliProbe = & (Join-Path $cliDir $cliExeName) --help 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Packaged CLI failed to start on shared cli/dotnet runtime: $($cliProbe -join [Environment]::NewLine)"
    }
} finally {
    $env:FUFUCODE_DATA_ROOT = $previousData
    $env:DOTNET_ROOT = $previousDotnet
    $env:DOTNET_ROOT_X64 = $previousDotnetX64
    if (Test-Path -LiteralPath $cliProbeData) { Remove-Item -LiteralPath $cliProbeData -Recurse -Force -ErrorAction SilentlyContinue }
}

# 两个平台都带 FUI；Windows 的入口只读 current.txt，独立版本目录内没有第二份运行时。
$fuiRoot = Join-Path $packageRoot 'fui'
$fuiPayload = if ($isWindowsTarget) { Join-Path $fuiRoot "versions/$AppVersion" } else { $fuiRoot }
& (Join-Path $PSScriptRoot 'publish-fui.ps1') -RuntimeIdentifier $RuntimeIdentifier -Configuration Release `
    -OutputDirectory $fuiPayload -ArtifactsPath $ArtifactsPath -AppVersion $AppVersion -SharedRuntime
if ($LASTEXITCODE -ne 0) { throw 'FUI publish failed.' }
if ($isWindowsTarget) {
    Move-Item -LiteralPath (Join-Path $fuiPayload 'fui.exe') -Destination (Join-Path $fuiRoot 'fui.exe')
    Set-Content -LiteralPath (Join-Path $fuiRoot 'current.txt') -Value "versions/$AppVersion/fui.dll" -Encoding Ascii
}

# FumoHost 后台会话宿主：与 FUI 同构（共享 cli/dotnet；Windows 通过 host/FumoHost.exe + current.txt 原子热切换版本）。
$hostRoot = Join-Path $packageRoot 'host'
$hostPayload = if ($isWindowsTarget) { Join-Path $hostRoot "versions/$AppVersion" } else { $hostRoot }
& (Join-Path $PSScriptRoot 'publish-daemon.ps1') -RuntimeIdentifier $RuntimeIdentifier -Configuration Release `
    -OutputDirectory $hostPayload -ArtifactsPath $ArtifactsPath -AppVersion $AppVersion -SharedRuntime
if ($LASTEXITCODE -ne 0) { throw 'FumoHost publish failed.' }
if ($isWindowsTarget) {
    Move-Item -LiteralPath (Join-Path $hostPayload 'FumoHost.exe') -Destination (Join-Path $hostRoot 'FumoHost.exe')
    Set-Content -LiteralPath (Join-Path $hostRoot 'current.txt') -Value "versions/$AppVersion/FumoHost.dll" -Encoding Ascii
}

# 非 Windows 包额外携带 sh 入口与用户级安装脚本，并做污染 DOTNET_ROOT_X64 的真实冒烟。
if (-not $isWindowsTarget) {
    $linux = Join-Path $PSScriptRoot 'linux'
    $binDir = Join-Path $packageRoot 'bin'
    New-Item -ItemType Directory -Force $binDir | Out-Null
    Copy-Item -LiteralPath (Join-Path $linux 'fufucode'), (Join-Path $linux 'fui') -Destination $binDir -Force
    # ffc：Linux 端的 CLI 短名，与 fufucode 同一 sh 入口。
    Copy-Item -LiteralPath (Join-Path $linux 'fufucode') -Destination (Join-Path $binDir 'ffc') -Force
    Copy-Item -LiteralPath (Join-Path $linux 'install.sh') -Destination $packageRoot -Force
    & chmod +x (Join-Path $binDir 'fufucode') (Join-Path $binDir 'ffc') (Join-Path $binDir 'fui') (Join-Path $packageRoot 'install.sh') `
        (Join-Path $cliDir 'FuFuCode.Cli') (Join-Path $packageRoot 'fui/fui') (Join-Path $packageRoot 'host/FumoHost')
    if ($LASTEXITCODE -ne 0) { throw 'chmod failed.' }

    # 污染宿主 DOTNET_ROOT / DOTNET_ROOT_X64 / DOTNET_ROOT_ARM64，验证 bin/* 入口不依赖外部 .NET 运行时。
    $linuxProbeData = Join-Path ([IO.Path]::GetTempPath()) ('fufucode-linux-bin-probe-' + [Guid]::NewGuid().ToString('N'))
    $prevData = $env:FUFUCODE_DATA_ROOT
    $prevRoot = $env:DOTNET_ROOT
    $prevX64 = $env:DOTNET_ROOT_X64
    $prevArm64 = $env:DOTNET_ROOT_ARM64
    try {
        $env:FUFUCODE_DATA_ROOT = $linuxProbeData
        if (-not $FrameworkDependent) {
            $env:DOTNET_ROOT = '/fufucode-nonexistent-dotnet-probe'
            $env:DOTNET_ROOT_X64 = '/fufucode-nonexistent-dotnet-probe'
            $env:DOTNET_ROOT_ARM64 = '/fufucode-nonexistent-dotnet-probe'
        }
        foreach ($entry in @(@('bin/fufucode', '--help'), @('bin/ffc', '--help'), @('bin/fui', '--help'))) {
            $out = & (Join-Path $packageRoot $entry[0]) $entry[1] 2>&1
            if ($LASTEXITCODE -ne 0) {
                throw "Packaged Linux entry '$($entry[0]) $($entry[1])' failed under poisoned DOTNET_ROOT_X64: $($out -join [Environment]::NewLine)"
            }
        }
        if (-not $FrameworkDependent) {
            $env:DOTNET_ROOT = Join-Path $cliDir 'dotnet'
            $env:DOTNET_ROOT_X64 = Join-Path $cliDir 'dotnet'
            $env:DOTNET_ROOT_ARM64 = Join-Path $cliDir 'dotnet'
        }
        $hostOut = & (Join-Path $packageRoot 'host/FumoHost') --help 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "Packaged Linux FumoHost failed on shared cli/dotnet runtime: $($hostOut -join [Environment]::NewLine)"
        }
    } finally {
        $env:FUFUCODE_DATA_ROOT = $prevData
        $env:DOTNET_ROOT = $prevRoot
        $env:DOTNET_ROOT_X64 = $prevX64
        $env:DOTNET_ROOT_ARM64 = $prevArm64
        if (Test-Path -LiteralPath $linuxProbeData) { Remove-Item -LiteralPath $linuxProbeData -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# --- 分离符号文件（PDB），不随用户默认安装包发布 ---
$symbolsSuffix = if ($FrameworkDependent) { '-Slim' } else { '' }
$symbolsDir = Join-Path $root "out/symbols$symbolsSuffix"
if (Test-Path -LiteralPath $symbolsDir) { Remove-Item -LiteralPath $symbolsDir -Recurse -Force }
New-Item -ItemType Directory -Force $symbolsDir | Out-Null
$symbolsZip = Join-Path $root "out/FuFuCodeNative-Symbols$symbolsSuffix.zip"
if (Test-Path -LiteralPath $symbolsZip) { Remove-Item -LiteralPath $symbolsZip -Force }

$pdbFiles = Get-ChildItem -Path $packageRoot -Filter *.pdb -Recurse
Write-Host ("Found {0} PDB files ({1:N2} MB), separating to symbols archive..." -f $pdbFiles.Count, (($pdbFiles | Measure-Object -Property Length -Sum).Sum / 1MB))
foreach ($pdb in $pdbFiles) {
    $rel = $pdb.FullName.Substring($packageRoot.Length).TrimStart('\', '/')
    $dest = Join-Path $symbolsDir $rel
    New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
    Move-Item -LiteralPath $pdb.FullName -Destination $dest -Force
}
Compress-Archive -Path (Join-Path $symbolsDir '*') -DestinationPath $symbolsZip -Force
Write-Host "Symbols archive created: $symbolsZip ($([Math]::Round((Get-Item $symbolsZip).Length / 1MB, 2)) MB)"

# PDB 已独立归档；XAML 设计器也无需进入运行期。
foreach ($name in @('Microsoft.DiaSymReader.Native.amd64.dll', 'Avalonia.DesignerSupport.dll')) {
    $target = Join-Path $appPayload $name
    if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force }
}

# --- 2. 原生包不得包含任何 Node/Pi 载荷 ---
# 这些路径一旦出现，说明发布把托管运行时又带了回来，必须在打包期失败而不是留到安装后。
$forbidden = @('runtime', 'extensions', 'notices')
foreach ($name in $forbidden) {
    if (Test-Path -LiteralPath (Join-Path $packageRoot $name)) {
        throw "Native package must not contain '$name' (managed runtime/extension payload)."
    }
}

# 联合校验所有宿主与 ext/ 实际载荷，而非仅核对 App 根目录的旧黑名单。
& (Join-Path $PSScriptRoot 'assert-native-plugins.ps1') -PackageRoot $packageRoot

# --- 3. 原生启动器与说明（Windows 包才写 cmd/ps1 入口） ---
if ($RuntimeIdentifier -like 'win-*') {
Write-Host "Writing launchers..."
Set-Content -Path (Join-Path $packageRoot 'FuFuCode.cmd') -Value '@echo off
setlocal DisableDelayedExpansion
set "FUFUCODE_DATA_ROOT=%LocalAppData%\FuFuCode"
if not exist "%FUFUCODE_DATA_ROOT%" mkdir "%FUFUCODE_DATA_ROOT%"
set "APP_DIR=%~dp0app"
set "CLI_DIR=%~dp0cli"

if "%~1"=="" goto gui
"%CLI_DIR%\FuFuCode.Cli.exe" %*
exit /b %ERRORLEVEL%
:gui
"%APP_DIR%\FuFuCode.App.exe" %*
exit /b %ERRORLEVEL%
' -Encoding Ascii

Set-Content -Path (Join-Path $packageRoot 'cli/fufucode.cmd') -Value '@echo off
setlocal DisableDelayedExpansion
"%~dp0FuFuCode.Cli.exe" %*
exit /b %ERRORLEVEL%
' -Encoding Ascii

Set-Content -Path (Join-Path $packageRoot 'cli/ffc.cmd') -Value '@echo off
setlocal DisableDelayedExpansion
"%~dp0FuFuCode.Cli.exe" %*
exit /b %ERRORLEVEL%
' -Encoding Ascii

Set-Content -Path (Join-Path $packageRoot 'cli/FuFuCode.Cli.cmd') -Value '@echo off
setlocal DisableDelayedExpansion
"%~dp0FuFuCode.Cli.exe" %*
exit /b %ERRORLEVEL%
' -Encoding Ascii

Set-Content -Path (Join-Path $packageRoot 'FuFuCode.ps1') -Value '$ErrorActionPreference = ''Stop''
$Env:FUFUCODE_DATA_ROOT = Join-Path $Env:LocalAppData ''FuFuCode''
$null = New-Item -ItemType Directory -Force $Env:FUFUCODE_DATA_ROOT
$component = if ($args.Count -eq 0) { ''app\FuFuCode.App.exe'' } else { ''cli\FuFuCode.Cli.exe'' }
$exe = Join-Path $PSScriptRoot $component
& $exe @args
exit $LASTEXITCODE
' -Encoding Utf8
}

if (-not $isWindowsTarget) {
Set-Content -Path (Join-Path $packageRoot 'README.txt') -Value @"
FuFuCode native package ($RuntimeIdentifier, v$AppVersion)

Linux 3.0 ships CLI + FUI + FumoHost (plus bundled extensions).
Temporarily unsupported on Linux in 3.0 (Windows-only):
  - Desktop GUI (Avalonia App)
  - FuFuReFS checkpoint backend (Linux uses shadow-git checkpoints)
  - OS write isolation (fumo.write-isolation)

Install for the current user (no root needed):
  ./install.sh                  copies this folder to ~/.local/lib/fufucode and links
                                fufucode, ffc and fui into ~/.local/bin
  ./install.sh --prefix DIR     install somewhere else
  ./install.sh --uninstall      remove the installation; user data is kept

Run:
  fui                       full-screen terminal workbench
  fufucode [command]        run the CLI (interactive REPL if no arguments)
  ffc [command]             CLI short alias (same entry as fufucode)

Layout:
  cli/              lowest layer: FuFuCode.Cli$(if (-not $FrameworkDependent) { ' + shared .NET 11 runtime (cli/dotnet)' } else { ' (framework-dependent)' })
  fui/              terminal UI (fui, shares cli/dotnet)
  host/             persistent FumoHost daemon (FumoHost, shares cli/dotnet)
  ext/              bundled extension payloads shared by the hosts
  bin/              sh entries used by the links in ~/.local/bin (reads optional data-root.txt)
  integrity-native.sha256.json   SHA256 manifest of every shipped file

Data is written to ~/.local/share/FuFuCode (or `$XDG_DATA_HOME/FuFuCode); set FUFUCODE_DATA_ROOT or place
a data-root.txt file in the install root to use another folder.
Install Git for shadow-git workspace checkpoints, and libfontconfig1 for FUI image/diagram rendering.
"@
} else {
Set-Content -Path (Join-Path $packageRoot 'README.txt') -Value @"
FuFuCode native package (PKG-1)

Run:
  FuFuCode.exe              start the native app (GUI, no console)
  FuFuCode.exe <command>    run the CLI (for example: settings get --json)
  FuFuCode.cmd              legacy batch launcher (kept for scripting)
  FuFuCode.ps1              PowerShell launcher, same arguments as FuFuCode.cmd
  cli\fufucode.cmd          CLI REPL; installed cli/ is added to the user PATH
  cli\fufucode.exe          native CLI entry (preferred by PATH, direct Ctrl+C)
  cli\ffc.exe               CLI short alias (same entry as fufucode.exe)
  fufucode <command>        installed CLI (open a new terminal after installation)
  ffc <command>             installed CLI short alias

Layout:
  cli/              lowest layer: FuFuCode.Cli + fufucode.exe/ffc.exe$(if (-not $FrameworkDependent) { ' + shared .NET 11 runtime (cli/dotnet)' } else { ' (framework-dependent slim)' })
  app/              desktop GUI (shares cli/dotnet)
  fui/fui.exe       full-screen terminal UI; run fui in a new terminal after installing
  host/FumoHost.exe persistent FumoHost daemon (shares cli/dotnet)
  ext/              bundled plugin payloads shared by the hosts
  integrity-native.sha256.json   SHA256 manifest of every shipped file

FUMO runs in-process. No Node.js, Python or external agent is needed.
Install Git for workspace checkpoints. Configure a model endpoint before your first prompt.
Commands run with your account's permissions by default. The local event log can contain secrets.

FUMO is the only backend.

Data is written to %LocalAppData%\FuFuCode unless FUFUCODE_DATA_ROOT is set. Upgrading
from 1.x? Back up this directory first. FUMO 2.x does not migrate old .json session
snapshots. Keep the old version and a copy of the data if you need to read them.

The installer is unsigned. Compare your download with SHA256SUMS.txt on the release page.
"@
}

# --- Build marker: local channel discovery; release builds write the github channel ---
$buildChannel = if ($env:FUFUCODE_BUILD_CHANNEL) { $env:FUFUCODE_BUILD_CHANNEL } else { 'local' }
$githubRepo = $env:FUFUCODE_GITHUB_REPOSITORY
if ($buildChannel -eq 'github') {
    if ([string]::IsNullOrWhiteSpace($githubRepo)) { throw 'GitHub 包必须指定仓库坐标。' }
    if ((Test-Path -LiteralPath (Join-Path $appDir 'AvaloniaUI.Licensing.dll')) -or
        (Test-Path -LiteralPath (Join-Path $appPayload 'AvaloniaUI.Licensing.dll'))) { throw '公开包包含仅供本机使用的许可组件。' }
    foreach ($config in Get-ChildItem -LiteralPath $packageRoot -Recurse -File -Filter '*.runtimeconfig.json') {
        $props = (Get-Content -Raw -LiteralPath $config.FullName | ConvertFrom-Json).runtimeOptions.configProperties
        if ($props -and @($props.PSObject.Properties.Name -match '(?i)licen[cs]e').Count) {
            throw "公开包包含许可配置：$($config.Name)；拒绝归档。"
        }
    }
}
$buildCommit = $null
try { $buildCommit = (& git -C $root rev-parse --short=12 HEAD 2>$null); if ($LASTEXITCODE -ne 0) { $buildCommit = $null } } catch { }
$buildInfo = [ordered]@{
    version = $AppVersion
    builtAtUtc = (Get-Date).ToUniversalTime().ToString('o')
    channel = $buildChannel
}
if ($buildCommit) { $buildInfo.commit = $buildCommit.Trim() }
if (-not [string]::IsNullOrWhiteSpace($githubRepo)) { $buildInfo.githubRepository = $githubRepo }
if ($isWindowsTarget -and (Test-Path -LiteralPath $appPayload)) {
    $buildInfo | ConvertTo-Json -Depth 3 | Set-Content -Path (Join-Path $appPayload 'build-info.json') -Encoding Utf8
}
if (Test-Path -LiteralPath $cliDir) { $buildInfo | ConvertTo-Json -Depth 3 | Set-Content -Path (Join-Path $cliDir 'build-info.json') -Encoding Utf8 }
$buildInfo | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $fuiPayload 'build-info.json') -Encoding Utf8
$buildInfo | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $hostPayload 'build-info.json') -Encoding Utf8
Write-Host "Build marker: channel=$buildChannel version=$AppVersion"

Copy-Item -LiteralPath (Join-Path $root 'LICENSE'), (Join-Path $root 'THIRD-PARTY-NOTICES.md') -Destination $packageRoot
$noticeRoot = Join-Path $packageRoot 'licenses'
$noticeProjects = if ($isWindowsTarget) { @('FuFuCode.App','FuFuCode.Cli','FuFuCode.Fui','FuFuCode.Daemon') } else { @('FuFuCode.Cli','FuFuCode.Fui','FuFuCode.Daemon') }
$assetFiles = $noticeProjects | ForEach-Object { Join-Path $ArtifactsPath "obj/$_/project.assets.json" }
& (Join-Path $PSScriptRoot 'collect-notices.ps1') -Destination $noticeRoot -AssetsFiles $assetFiles -RuntimeIdentifier $RuntimeIdentifier
Copy-Item -LiteralPath (Join-Path $root 'assets/licenses/FUMO-RUNTIMES.txt') -Destination $noticeRoot

# --- 4. 发布文件完整性清单 ---
& (Join-Path $PSScriptRoot 'integrity.ps1') -Mode Write -PackageRoot $packageRoot -ManifestName 'integrity-native.sha256.json'

# --- 5. 归档（归档校验器同样按 integrity-native.sha256.json 逐文件校验） ---
Write-Host "Archiving native package..."
New-Item -ItemType Directory -Force (Split-Path $zipPath) | Out-Null
if ($isWindowsTarget) {
    & (Join-Path $PSScriptRoot 'archive-package.ps1') -PackageRoot $packageRoot -Destination $zipPath -ManifestName 'integrity-native.sha256.json'
} else {
    # tar 保留可执行位；归档前按清单复核，避免把与清单不符的目录打进包。
    & (Join-Path $PSScriptRoot 'integrity.ps1') -Mode Verify -PackageRoot $packageRoot -ManifestName 'integrity-native.sha256.json' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Package tree does not match its integrity manifest.' }
    $zipPath = Join-Path $root ("out/FuFuCode-$AppVersion-$RuntimeIdentifier" + $(if ($FrameworkDependent) { '-slim' } else { '' }) + '.tar.gz')
    & tar -czf $zipPath -C (Split-Path $packageRoot) $packageName
    if ($LASTEXITCODE -ne 0) { throw 'tar failed.' }
}
Write-Host "Package: $zipPath"
$zipSize = (Get-Item $zipPath).Length
Write-Host ("{0:N0} bytes ({1:N2} MB)" -f $zipSize, ($zipSize / 1MB))
Write-Host "Component sizes:"
Get-ChildItem -Directory $packageRoot | ForEach-Object {
    $size = (Get-ChildItem -Recurse -LiteralPath $_.FullName | Measure-Object -Property Length -Sum).Sum
    Write-Host ('  {0}: {1:N1} MB' -f $_.Name, ($size / 1MB))
}

# --- 6. Inno Setup 编译（仅 Windows；其它 RID 只产出 zip） ---
if ($RuntimeIdentifier -like 'win-*') {
    & (Join-Path $PSScriptRoot 'build-installer-version.ps1') -AppVersion $AppVersion -OutName $OutName `
        -IssName 'FuFuCode-Native.iss' -PackageRoot $packageRoot -PayloadRoot $packageName -NoManifest
    if ($LASTEXITCODE -ne 0) { throw 'Native installer build failed.' }
} else {
    Write-Host "Skipping Inno Setup installer for $RuntimeIdentifier (zip only)."
}

# --- 7. 独立发布可选插件分发包（out/ext，由 plugins-catalog.psd1 统一驱动） ---
$distRoot = Join-Path $root 'out/ext'
New-Item -ItemType Directory -Force $distRoot | Out-Null
# out/ext 也供开发期加载；仅清理旧发布 zip，不整树删除本机私有插件。
$previousZips = @(Get-ChildItem -LiteralPath $distRoot -File -Filter '*.zip')
if ($previousZips.Name -like '*.local*') { throw 'Private zip in release directory. Move it before packaging.' }
$previousZips | Remove-Item -Force

& (Join-Path $PSScriptRoot 'stage-plugins.ps1') -DistRoot $distRoot -DistOnly `
    -Configuration Release -RuntimeIdentifier $RuntimeIdentifier -ArtifactsPath $ArtifactsPath -AppVersion $AppVersion `
    -NoBuild -PluginOutputMapFile $pluginMap -CreateZips -DisableSourceLink:$false
if ($LASTEXITCODE -ne 0) { throw 'Plugin dist staging failed.' }

# --- 8. 生成官方主程序更新清单（仅默认自包含渠道） ---
$setupPath = Join-Path $root "out/$OutName.exe"
if ($isWindowsTarget -and -not $FrameworkDependent -and (Test-Path -LiteralPath $setupPath)) {
    $setupBytes = (Get-Item $setupPath).Length
    $setupSha256 = (Get-FileHash -Path $setupPath -Algorithm SHA256).Hash
    $updateManifest = [ordered]@{
        version = $AppVersion
        releaseDate = (Get-Date).ToUniversalTime().ToString("o")
        releaseNotes = "FuFuCode v$AppVersion。升级前请备份数据目录；2.x/3.x 不读取旧 1.x FUMO 会话快照。Linux 3.0 交付 CLI + FUI + FumoHost（不含桌面端/FuFuReFS/WriteIsolation）。变更详见 GitHub Release。"
        packageUrl = "$OutName.exe"
        sha256 = $setupSha256
        packageSizeBytes = $setupBytes
        minCompatibleVersion = if ([version]($AppVersion.Split('-')[0]) -ge [version]'2.0.0') { '2.0.0' } else { '1.0.0' }
        signaturePolicy = "Unsigned"
    }
    $feedJson = ConvertTo-Json $updateManifest -Depth 5
    Set-Content -Path (Join-Path $root 'out/feed.json') -Value $feedJson -Encoding Utf8
    Write-Host "Generated update feed manifest: out\feed.json (v$AppVersion, SHA-256: $setupSha256)"
}

Write-Host "PKG-1 Native packaging complete with slimmed plugin packages and update feed manifest."
