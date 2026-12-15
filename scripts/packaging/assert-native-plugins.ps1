<# Verify the staged tree, not just the project list: no private, optional or archived plugins in native hosts. #>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$PackageRoot)
$ErrorActionPreference = 'Stop'
$PackageRoot = (Resolve-Path -LiteralPath $PackageRoot).Path
$catalog = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'plugins-catalog.psd1')
$bundled = @($catalog.Plugins | Where-Object { $_.BundledInNativeSetup -and !$_.LocalOnly })
$payloads = @(Get-ChildItem -LiteralPath (Join-Path $PackageRoot 'ext') -Force)
if (!$bundled.Count -or $payloads.Count -ne $bundled.Count) {
    throw "Unexpected bundled plugins: $($payloads.Name -join ', ')"
}

$allowed = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($entry in $bundled) {
    $dir = Join-Path $PackageRoot $entry.StageSubdir
    $manifest = Get-Content -LiteralPath (Join-Path $dir 'manifest.json') -Raw -Encoding utf8 | ConvertFrom-Json
    if ($entry.StageSubdir -cne "ext/$($entry.Id)" -or $manifest.id -cne $entry.Id -or
        ![object]::Equals($manifest.enabledByDefault, $true)) {
        throw "Expected a default-enabled plugin at ext/$($entry.Id)."
    }
    foreach ($dll in @($entry.Dll) + @($entry.ExtraDlls)) {
        if (!$dll) { continue }
        $path = Join-Path $dir $dll
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing plugin assembly: $path" }
        [void]$allowed.Add([IO.Path]::GetFullPath($path))
    }
}

# A bundled extension must still be a standalone payload, never a static App/CLI/FUI/daemon dependency.
foreach ($file in Get-ChildItem -LiteralPath $PackageRoot -Recurse -File -Filter '*.dll') {
    if ($file.Name -match '^FuFuCode\.(AutoDev|Store)\.' -or $file.Name -like 'Microsoft.Web.WebView2.*' -or $file.Name -eq 'WebView2Loader.dll' -or
        (($file.Name -like 'FuFuCode.Extensions.*' -or $file.Name -eq 'FuFuCode.HeadlessUi.dll') -and !$allowed.Contains($file.FullName))) {
        throw "Unexpected assembly in native package: $($file.FullName)"
    }
}
