<# Offline payload test. Use real manifests, the real stage/zip path and synthetic build outputs; no SDK build. #>
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$catalog = Import-PowerShellDataFile (Join-Path $PSScriptRoot 'plugins-catalog.psd1')
$public = @($catalog.Plugins | Where-Object { !$_.LocalOnly })
$bundled = @('agent.browser-use', 'diagram.drawio', 'diagram.plantuml', 'island.token-meter', 'sidebar.context', 'sidebar.info', 'sidebar.plan', 'sidebar.sessions', 'tool.antifufu')
$optional = @('tool.headless-ui')
$stage = Join-Path $PSScriptRoot 'stage-plugins.ps1'
$verify = Join-Path $PSScriptRoot 'assert-native-plugins.ps1'

function Assert-Set([string]$label, [string[]]$expected, [string[]]$actual) {
    if (($expected.Count -ne $actual.Count) -or (Compare-Object $expected $actual -CaseSensitive)) {
        throw "$label mismatch: $($actual -join ', ')"
    }
}

Assert-Set 'public plugins' ($bundled + $optional) $public.Id
Assert-Set 'bundled plugins' $bundled @($public | Where-Object BundledInNativeSetup | ForEach-Object Id)
$expectedProjects = @($public | ForEach-Object { @($_.Project) + @($_.ExtraProjects) } | Where-Object { $_ })
[xml]$build = Get-Content (Join-Path $root 'build/Plugins.Build.csproj') -Raw
$projects = @($build.Project.ItemGroup.ProjectReference | ForEach-Object { $_.Include.Replace('\', '/').Substring(3) })
Assert-Set 'MSBuild projects' $expectedProjects $projects
$sln = Get-Content (Join-Path $root 'FuFuCode.sln') -Raw
$solutionProjects = @([regex]::Matches($sln, '"(ext\\[^"\r\n]+\.csproj)"') | ForEach-Object { $_.Groups[1].Value.Replace('\', '/') })
Assert-Set 'solution plugins' $expectedProjects $solutionProjects
if ($sln -match 'FuFuCode\.(AutoDev|Store)\b') { throw 'Retired project still in solution.' }

$tmp = [IO.Directory]::CreateTempSubdirectory('ffc-plugin-staging-').FullName
try {
    $map = Join-Path $tmp 'plugins.txt'
    $native = Join-Path $tmp 'native'
    $dist = Join-Path $tmp 'dist'
    $foreign = @('FuFuCode.AutoDev.dll', 'FuFuCode.Store.dll', 'Microsoft.Web.WebView2.Core.dll', 'WebView2Loader.dll',
        'FuFuCode.Extensions.InteractiveUI.dll', 'FuFuCode.Extensions.PerformanceMonitor.dll')
    foreach ($entry in $public) {
        $src = [IO.Directory]::CreateDirectory((Join-Path $tmp "build/$($entry.Id)")).FullName
        foreach ($dllName in @($entry.Dll) + @($entry.ExtraDlls) | Where-Object { $_ }) {
            $dll = Join-Path $src $dllName
            Add-Content -LiteralPath $map -Value $dll -Encoding utf8
            [IO.File]::WriteAllText($dll, 'fixture')
        }
        foreach ($name in $foreign) { [IO.File]::WriteAllText((Join-Path $src $name), 'fixture') }
        [IO.File]::WriteAllText((Join-Path $src 'manifest.json'), '{"id":"stale"}')
    }
    & $stage -AppStageDir $native -BundledOnly -NoBuild -PluginOutputMapFile $map
    & $verify -PackageRoot $native
    Assert-Set 'native payload' $bundled @(Get-ChildItem (Join-Path $native 'ext') -Name)
    & $stage -DistRoot $dist -DistOnly -NoBuild -PluginOutputMapFile $map -CreateZips
    $ids = foreach ($zip in Get-ChildItem -LiteralPath $dist -File -Filter '*.zip') {
        $archive = [IO.Compression.ZipFile]::OpenRead($zip.FullName)
        try {
            $reader = [IO.StreamReader]::new($archive.GetEntry('manifest.json').Open())
            try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
            $entry = $public | Where-Object Id -eq $manifest.id
            if (!$entry -or ($archive.Entries.Name | Where-Object { $_ -in $foreign })) {
                throw "Unexpected assembly in $($zip.Name)"
            }
            foreach ($dllName in @($entry.Dll) + @($entry.ExtraDlls) | Where-Object { $_ }) {
                if (!$archive.GetEntry($dllName)) { throw "Missing assembly $dllName in $($zip.Name)" }
            }
            if (($manifest.id -in $bundled) -ne [bool]$manifest.enabledByDefault) { throw "Wrong default: $($manifest.id)" }
            $manifest.id
        } finally { $archive.Dispose() }
    }
    Assert-Set 'zip payload' ($bundled + $optional) $ids

    # Verify the guard also covers nested host paths and archived extensions copied outside ext/.
    $app = [IO.Directory]::CreateDirectory((Join-Path $native 'app/versions/fixture')).FullName
    foreach ($name in $foreign + @('FuFuCode.Extensions.SideChat.dll', 'FuFuCode.Extensions.SidebarJobs.dll', 'FuFuCode.Extensions.Notifications.dll', 'FuFuCode.Extensions.Memory.dll', 'FuFuCode.Extensions.CronSchedules.dll')) {
        $file = Join-Path $app $name
        [IO.File]::WriteAllText($file, 'fixture')
        try {
            & $verify -PackageRoot $native
            throw "Accepted unexpected assembly $name"
        } catch { if ($_.Exception.Message -notlike 'Unexpected assembly in native package:*') { throw } }
        finally { [IO.File]::Delete($file) }
    }
    Write-Host "PASS plugin staging: $($bundled.Count) bundled, $($ids.Count) public zips; archived and stale host payloads rejected."
} finally { [IO.Directory]::Delete($tmp, $true) }
