<#
Default Test-Impact-Analysis (TIA) runner for FuFuCode.
  T0 (default): changed files -> minimal fast targeted cases (target <= 15s)
  T1 (-Impact): changed files -> broader impacted & heavy cases (escalates core contracts to T2)
  T2 (-Full):   full offline regression via scripts/test-offline.ps1 -MaxParallel 6 (target <= 60s -NoBuild)
Docs-only changes run scripts/check-docs.ps1 with 0 .NET builds or tests.
Examples:
  pwsh scripts/test.ps1
  pwsh scripts/test.ps1 -Impact -Files src/FuFuCode.Daemon/Labmen/TeamHooks.cs
  pwsh scripts/test.ps1 -Full -NoBuild -ArtifactsPath tmp/artifacts-my-session
  pwsh scripts/test.ps1 -Suite FuFuCode.Fumo.Tests -Case elevation,permission-locks
  pwsh scripts/test.ps1 -List
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Impact,
    [switch]$Full,
    [switch]$NoBuild,
    [string[]]$Files = @(),
    [string[]]$Suite = @(),
    [string[]]$Case = @(),
    [ValidateSet('', 'fast', 'heavy')][string]$Tag = '',
    [ValidateRange(0, 16)][int]$Parallel = 0,
    [string]$ArtifactsPath = '',
    [string]$OutputDirectory = '',
    [switch]$List,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$map = Import-PowerShellDataFile -Path (Join-Path $PSScriptRoot 'test-map.psd1')
$wallClock = [Diagnostics.Stopwatch]::StartNew()

function ConvertTo-GlobRegex([string]$glob) {
    $norm = $glob.Replace('\', '/')
    $sb = [System.Text.StringBuilder]::new('^')
    for ($i = 0; $i -lt $norm.Length; $i++) {
        $c = $norm[$i]
        if ($c -eq '*') {
            if ($i + 1 -lt $norm.Length -and $norm[$i + 1] -eq '*') {
                $i++
                if ($i + 1 -lt $norm.Length -and $norm[$i + 1] -eq '/') {
                    $i++
                    [void]$sb.Append('(?:.*/)?')
                } else {
                    [void]$sb.Append('.*')
                }
            } else {
                [void]$sb.Append('[^/]*')
            }
        } elseif ($c -eq '?') {
            [void]$sb.Append('[^/]')
        } else {
            [void]$sb.Append([regex]::Escape($c))
        }
    }
    [void]$sb.Append('$')
    return [regex]::new($sb.ToString(), [Text.RegularExpressions.RegexOptions]::IgnoreCase)
}

function Test-AnyGlob([string]$path, [string[]]$globs) {
    foreach ($g in $globs) {
        if ((ConvertTo-GlobRegex $g).IsMatch($path)) { return $true }
    }
    return $false
}

function Get-ChangedFiles {
    $set = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    Push-Location $root
    try {
        foreach ($line in (& git diff --name-only HEAD 2>$null)) {
            if ($line) { [void]$set.Add($line.Replace('\', '/').Trim()) }
        }
        foreach ($line in (& git ls-files --others --exclude-standard 2>$null)) {
            if ($line) { [void]$set.Add($line.Replace('\', '/').Trim()) }
        }
    } finally {
        Pop-Location
    }
    return @($set | Sort-Object)
}

function Invoke-FullSuite([string]$reason) {
    Write-Host "Tier: T2 (Full) — $reason"
    $argsList = @(
        '-NoProfile', '-File', (Join-Path $PSScriptRoot 'test-offline.ps1'),
        '-Configuration', $Configuration,
        '-MaxParallel', $(if ($Parallel -gt 0) { $Parallel } else { 6 })
    )
    if ($NoBuild) { $argsList += '-NoBuild' }
    if ($ArtifactsPath) { $argsList += @('-ArtifactsPath', $ArtifactsPath) }
    if ($OutputDirectory) { $argsList += @('-OutputDirectory', $OutputDirectory) }
    if ($DryRun) {
        Write-Host ("DRYRUN: pwsh " + ($argsList -join ' '))
        exit 0
    }
    & pwsh @argsList
    exit $LASTEXITCODE
}

function Get-SuiteExe([string]$projectName) {
    $proj = Join-Path $root "tests/$projectName/$projectName.csproj"
    [xml]$def = Get-Content -LiteralPath $proj -Raw
    $assembly = @($def.Project.PropertyGroup.AssemblyName | Where-Object { $_ }) | Select-Object -First 1
    if (!$assembly) { $assembly = $projectName }
    $ext = if ($IsWindows) { '.exe' } else { '' }
    if ($ArtifactsPath) {
        return Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "bin/$projectName/$($Configuration.ToLowerInvariant())/$assembly$ext"
    }
    return Join-Path $root "tests/$projectName/bin/$Configuration/net11.0/$assembly$ext"
}

function Get-HostExe {
    $name = "FumoHost$(if ($IsWindows) { '.exe' })"
    if ($ArtifactsPath) {
        return Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "bin/FuFuCode.Daemon/$($Configuration.ToLowerInvariant())/$name"
    }
    return Join-Path $root "src/FuFuCode.Daemon/bin/$Configuration/net11.0/$name"
}

function Test-NeedsRestore([string]$projectPath, [string[]]$changed) {
    foreach ($f in $changed) {
        if ($f -like '*.csproj' -or $f -eq 'Directory.Packages.props' -or $f -eq 'Directory.Build.props' -or $f -eq 'global.json') {
            return $true
        }
    }
    $projName = [IO.Path]::GetFileNameWithoutExtension($projectPath)
    $assets = if ($ArtifactsPath) {
        Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "obj/$projName/project.assets.json"
    } else {
        Join-Path (Split-Path $projectPath) 'obj/project.assets.json'
    }
    return !(Test-Path -LiteralPath $assets -PathType Leaf)
}

if ($List) {
    $allSuites = @('FuFuCode.Fumo.Tests', 'FuFuCode.Host.Tests', 'FuFuCode.Fui.Tests', 'FuFuCode.App.Tests', 'FuFuCode.Extensions.Tests')
    $targets = if ($Suite.Count -gt 0) { $Suite } else { $allSuites }
    foreach ($s in $targets) {
        $exe = Get-SuiteExe $s
        if (!(Test-Path -LiteralPath $exe)) {
            Write-Host "=== $s (not built: $exe) ==="
            continue
        }
        Write-Host "=== $s ==="
        & $exe --list
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    exit 0
}

if ($Full) {
    Invoke-FullSuite 'explicit -Full requested'
}

$planSuites = [ordered]@{}
$planScripts = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$runWorkspace = $false
$changed = @()

function Ensure-SuitePlan([string]$project) {
    if (!$planSuites.Contains($project)) {
        $planSuites[$project] = [ordered]@{
            Cases = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            Tags = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            RunAll = $false
        }
    }
    return $planSuites[$project]
}

if ($Suite.Count -gt 0) {
    foreach ($s in $Suite) {
        $p = Ensure-SuitePlan $s
        if ($Case.Count -gt 0) {
            foreach ($c in $Case) { [void]$p.Cases.Add($c) }
        }
        if ($Tag) {
            [void]$p.Tags.Add($Tag)
        }
        if ($Case.Count -eq 0 -and !$Tag) {
            $p.RunAll = $true
        }
    }
} else {
    $changed = if ($Files.Count -gt 0) {
        @($Files | ForEach-Object { $_.Replace('\', '/').Trim().TrimStart('./') } | Where-Object { $_ } | Sort-Object -Unique)
    } else {
        Get-ChangedFiles
    }
    if ($changed.Count -eq 0) {
        Write-Host 'No changed files detected. Running docs check + smoke (use -Full for T2 or -Files <path> to target).'
        $p = Ensure-SuitePlan 'FuFuCode.Fumo.Tests'
        [void]$p.Cases.Add('contracts')
    } else {
        $nonDocs = @($changed | Where-Object { !(Test-AnyGlob $_ $map.DocsOnlyGlobs) })
        if ($nonDocs.Count -eq 0) {
            Write-Host ("Tier: T0 (Docs-only) — {0} file(s); 0 .NET tests scheduled." -f $changed.Count)
            if ($DryRun) { Write-Host 'DRYRUN: pwsh -NoProfile -File scripts/check-docs.ps1'; exit 0 }
            & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'check-docs.ps1')
            $code = $LASTEXITCODE
            Write-Host ("Total wall time: {0}s" -f [math]::Round($wallClock.Elapsed.TotalSeconds, 2))
            exit $code
        }

        $globalHit = @($nonDocs | Where-Object { Test-AnyGlob $_ $map.GlobalEscalationGlobs })
        if ($globalHit.Count -gt 0 -and $Impact) {
            Invoke-FullSuite ("global build/config change: " + ($globalHit -join ', '))
        }
        if ($globalHit.Count -gt 0) {
            Write-Host ("Note: global change ({0}); T0 runs minimal contract smoke (pass -Impact or -Full to escalate)." -f ($globalHit -join ', '))
            $p = Ensure-SuitePlan 'FuFuCode.Fumo.Tests'
            foreach ($c in @('kernel', 'microkernel', 'contracts')) { [void]$p.Cases.Add($c) }
        }

        $unmatched = [System.Collections.Generic.List[string]]::new()
        foreach ($file in $nonDocs) {
            $matched = $false
            foreach ($rule in $map.Rules) {
                if (!(Test-AnyGlob $file $rule.Globs)) { continue }
                $matched = $true
                if ($Impact -and $rule.EscalateToFull) {
                    Invoke-FullSuite ("rule '$($rule.Name)' escalated on $file")
                }
                if ($rule.Scripts) {
                    foreach ($sc in $rule.Scripts) { [void]$planScripts.Add($sc) }
                }
                if ($rule.Suites) {
                    foreach ($entry in $rule.Suites) {
                        $p = Ensure-SuitePlan $entry.Project
                        $selectedCases = if ($Impact -and $entry.ImpactCases) { $entry.ImpactCases } elseif ($entry.FastCases) { $entry.FastCases } else { @() }
                        $selectedTags = if ($Impact -and $entry.ImpactTags) { $entry.ImpactTags } elseif ($entry.FastTags) { $entry.FastTags } else { @() }
                        if ($Impact -and $entry.Workspace) { $runWorkspace = $true }
                        foreach ($c in $selectedCases) { [void]$p.Cases.Add($c) }
                        foreach ($t in $selectedTags) { [void]$p.Tags.Add($t) }
                        if ($selectedCases.Count -eq 0 -and $selectedTags.Count -eq 0) { $p.RunAll = $true }
                    }
                }
                break
            }
            if (!$matched -and !(Test-AnyGlob $file $map.GlobalEscalationGlobs)) {
                $unmatched.Add($file)
            }
        }
        if ($unmatched.Count -gt 0) {
            if ($Impact) {
                Invoke-FullSuite ("unmapped file(s): " + ($unmatched -join ', '))
            }
            Write-Host ("Note: unmapped file(s) ({0}); T0 runs minimal kernel smoke (pass -Impact to run T2)." -f ($unmatched -join ', '))
            $p = Ensure-SuitePlan 'FuFuCode.Fumo.Tests'
            foreach ($c in @('contracts', 'kernel')) { [void]$p.Cases.Add($c) }
        }
        if ($Tag) {
            foreach ($k in @($planSuites.Keys)) {
                $planSuites[$k].Tags.Clear()
                [void]$planSuites[$k].Tags.Add($Tag)
                $planSuites[$k].RunAll = $false
            }
        }
        if ($Case.Count -gt 0) {
            foreach ($k in @($planSuites.Keys)) {
                $planSuites[$k].Cases.Clear()
                foreach ($c in $Case) { [void]$planSuites[$k].Cases.Add($c) }
                $planSuites[$k].RunAll = $false
            }
        }
    }
}

$tierLabel = if ($Impact) { 'T1 (Impact)' } else { 'T0 (Fast)' }
Write-Host ("Tier: $tierLabel — {0} suite(s), {1} script(s){2}" -f $planSuites.Count, $planScripts.Count, $(if ($runWorkspace) { ' + workspace' } else { '' }))
foreach ($k in $planSuites.Keys) {
    $entry = $planSuites[$k]
    $desc = if ($entry.RunAll) { 'all' } else {
        $parts = @()
        if ($entry.Cases.Count -gt 0) { $parts += 'cases=[' + (($entry.Cases | Sort-Object) -join ',') + ']' }
        if ($entry.Tags.Count -gt 0) { $parts += 'tags=[' + (($entry.Tags | Sort-Object) -join ',') + ']' }
        $parts -join ' '
    }
    Write-Host "  - $k : $desc"
}
foreach ($sc in ($planScripts | Sort-Object)) { Write-Host "  - script:$sc" }
if ($DryRun) { exit 0 }

$dotnetRoot = & dotnet msbuild (Join-Path $root 'src/FuFuCode.Cli/FuFuCode.Cli.csproj') -nologo -getProperty:NetCoreRoot
if ($LASTEXITCODE -ne 0 -or !$dotnetRoot) { throw 'Cannot locate the selected .NET SDK.' }
$arch = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToUpperInvariant()

if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $root ('tmp/tia-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
}
$output = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)).FullName
$fixtures = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('fufu-tia-' + [guid]::NewGuid().ToString('N').Substring(0, 8)))).FullName
$failed = [System.Collections.Generic.List[string]]::new()

try {
    # Incremental single-project builds only for targeted suites.
    if (!$NoBuild -and $planSuites.Count -gt 0) {
        $buildSw = [Diagnostics.Stopwatch]::StartNew()
        foreach ($projName in $planSuites.Keys) {
            $projPath = Join-Path $root "tests/$projName/$projName.csproj"
            $bArgs = @('build', $projPath, '-c', $Configuration, '--nologo', '-v:q')
            if ($ArtifactsPath) { $bArgs += @('--artifacts-path', $ArtifactsPath) }
            if (!(Test-NeedsRestore $projPath $changed)) { $bArgs += '--no-restore' }
            & dotnet @bArgs
            if ($LASTEXITCODE -ne 0) { throw "Build failed for $projName" }
        }
        Write-Host ("Incremental build: {0}s" -f [math]::Round($buildSw.Elapsed.TotalSeconds, 2))
    }

    $hostExePath = Get-HostExe
    $defaultPar = if ($Parallel -gt 0) { $Parallel } else { 6 }

    foreach ($projName in $planSuites.Keys) {
        $entry = $planSuites[$projName]
        $exe = Get-SuiteExe $projName
        if (!(Test-Path -LiteralPath $exe)) { throw "Missing apphost: $exe (build first or omit -NoBuild)." }

        $cliArgs = [System.Collections.Generic.List[string]]::new()
        $cliArgs.Add('--parallel')
        $cliArgs.Add($defaultPar.ToString())
        if ($entry.Cases.Count -gt 0) {
            foreach ($c in ($entry.Cases | Sort-Object)) {
                $cliArgs.Add('--case')
                $cliArgs.Add($c)
            }
        }
        if ($entry.Tags.Count -eq 1) {
            $cliArgs.Add('--tag')
            $cliArgs.Add(@($entry.Tags)[0])
        }

        $prev = @{}
        $overrides = @{
            DOTNET_ROOT = $dotnetRoot
            "DOTNET_ROOT_$arch" = $dotnetRoot
            FUFUCODE_DATA_ROOT = (Join-Path $output "data/$projName")
            FUFUCODE_TEST_ROOT = (Join-Path $fixtures $projName)
            FUFUCODE_GIT_TEST_ROOT = (Join-Path $fixtures $projName)
            FUFUCODE_SKIP_UI_GROUP = '1'
            FUFUCODE_TEST_PARALLEL = $defaultPar.ToString()
        }
        if (Test-Path -LiteralPath $hostExePath -PathType Leaf) { $overrides['FUFUCODE_HOST_EXE'] = $hostExePath }
        if ($projName -eq 'FuFuCode.Fui.Tests') { $overrides['TERM'] = 'xterm-256color' }
        [void][IO.Directory]::CreateDirectory($overrides['FUFUCODE_TEST_ROOT'])
        foreach ($k in $overrides.Keys) {
            $prev[$k] = [Environment]::GetEnvironmentVariable($k)
            [Environment]::SetEnvironmentVariable($k, $overrides[$k])
        }
        foreach ($rk in @('FUFUCODE_REAL_MODEL_TEST', 'FUFUCODE_REAL_PERSISTENCE_MODEL_TEST', 'FUFUCODE_TEST_SHUSHENG_API_KEY', 'NO_COLOR')) {
            $prev[$rk] = [Environment]::GetEnvironmentVariable($rk)
            [Environment]::SetEnvironmentVariable($rk, $null)
        }
        $sw = [Diagnostics.Stopwatch]::StartNew()
        try {
            & $exe @($cliArgs.ToArray())
            $ec = $LASTEXITCODE
        } finally {
            foreach ($k in $prev.Keys) { [Environment]::SetEnvironmentVariable($k, $prev[$k]) }
        }
        $elapsed = [math]::Round($sw.Elapsed.TotalSeconds, 2)
        if ($ec -ne 0) {
            $failed.Add("$projName (exit $ec)")
            Write-Host "$projName : Failed (exit $ec, ${elapsed}s)"
        } else {
            Write-Host "$projName : Passed (${elapsed}s)"
        }

        if ($runWorkspace -and $projName -eq 'FuFuCode.Host.Tests') {
            $wRoot = Join-Path $fixtures 'Host.Workspace'
            [void][IO.Directory]::CreateDirectory($wRoot)
            $prevData = [Environment]::GetEnvironmentVariable('FUFUCODE_DATA_ROOT')
            $prevTest = [Environment]::GetEnvironmentVariable('FUFUCODE_TEST_ROOT')
            $prevGit = [Environment]::GetEnvironmentVariable('FUFUCODE_GIT_TEST_ROOT')
            [Environment]::SetEnvironmentVariable('FUFUCODE_DATA_ROOT', (Join-Path $output 'data/Host.Workspace'))
            [Environment]::SetEnvironmentVariable('FUFUCODE_TEST_ROOT', $wRoot)
            [Environment]::SetEnvironmentVariable('FUFUCODE_GIT_TEST_ROOT', $wRoot)
            $wsw = [Diagnostics.Stopwatch]::StartNew()
            try {
                & $exe --workspace
                $wec = $LASTEXITCODE
            } finally {
                [Environment]::SetEnvironmentVariable('FUFUCODE_DATA_ROOT', $prevData)
                [Environment]::SetEnvironmentVariable('FUFUCODE_TEST_ROOT', $prevTest)
                [Environment]::SetEnvironmentVariable('FUFUCODE_GIT_TEST_ROOT', $prevGit)
            }
            $wel = [math]::Round($wsw.Elapsed.TotalSeconds, 2)
            if ($wec -ne 0) {
                $failed.Add("FuFuCode.Host.Tests (--workspace) (exit $wec)")
                Write-Host "FuFuCode.Host.Tests (--workspace) : Failed (exit $wec, ${wel}s)"
            } else {
                Write-Host "FuFuCode.Host.Tests (--workspace) : Passed (${wel}s)"
            }
        }
    }

    $scriptDefs = @{
        'ext.fufu-magpie' = @{ Tool = 'node'; Args = @('--test', 'ext/fufu-magpie/tests/fufucode.agent.test.js'); WorkDir = $root }
        'ext.browser-extension-src' = @{ Tool = 'bun'; Args = @('test'); WorkDir = (Join-Path $root 'ext/browser-extension-src') }
        'src.web' = @{ Tool = 'bun'; Args = @('test'); WorkDir = (Join-Path $root 'src/web') }
        'packaging.archive' = @{ Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'scripts/packaging/test-archive.ps1'); WorkDir = $root }
        'packaging.plugin-staging' = @{ Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'scripts/packaging/test-plugin-staging.ps1'); WorkDir = $root }
        'packaging.collect-notices' = @{ Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'scripts/packaging/test-collect-notices.ps1'); WorkDir = $root }
    }
    foreach ($sc in ($planScripts | Sort-Object)) {
        $def = $scriptDefs[$sc]
        if (!$def -or !(Test-Path -LiteralPath $def.WorkDir)) { continue }
        $cmd = Get-Command $def.Tool -ErrorAction SilentlyContinue
        if (!$cmd) {
            Write-Host "script:$sc : Skipped ($($def.Tool) not installed)"
            continue
        }
        $sw = [Diagnostics.Stopwatch]::StartNew()
        Push-Location $def.WorkDir
        try {
            & $cmd.Source @($def.Args)
            $ec = $LASTEXITCODE
        } finally {
            Pop-Location
        }
        $elapsed = [math]::Round($sw.Elapsed.TotalSeconds, 2)
        if ($ec -ne 0) {
            $failed.Add("script:$sc (exit $ec)")
            Write-Host "script:$sc : Failed (exit $ec, ${elapsed}s)"
        } else {
            Write-Host "script:$sc : Passed (${elapsed}s)"
        }
    }
} finally {
    try { Remove-Item -LiteralPath $fixtures -Recurse -Force -ErrorAction SilentlyContinue } catch {}
    if ($failed.Count -eq 0 -and !$PSBoundParameters.ContainsKey('OutputDirectory')) {
        try { Remove-Item -LiteralPath $output -Recurse -Force -ErrorAction SilentlyContinue } catch {}
    }
}

Write-Host ("Total wall time: {0}s" -f [math]::Round($wallClock.Elapsed.TotalSeconds, 2))
if ($failed.Count -gt 0) {
    Write-Error ("Failed: " + ($failed -join ', '))
    exit 1
}
