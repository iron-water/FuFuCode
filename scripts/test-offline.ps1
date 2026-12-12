<#
Runs the solution's executable regression suites without live model probes.
Runs on Windows and Linux; requires .NET 11 and Git.
Examples: pwsh scripts/test-offline.ps1
          pwsh scripts/test-offline.ps1 -NoBuild -Suite FuFuCode.Fumo.Tests
          pwsh scripts/test-offline.ps1 -MaxParallel 1
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [string[]]$Suite = @(),
    [switch]$NoBuild,
    [ValidateRange(1, 3600)][int]$TimeoutSeconds = 600,
    [ValidateRange(1, 16)][int]$MaxParallel = 4,
    [string]$OutputDirectory = '',
    [string]$ArtifactsPath = ''
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $root ('tmp/offline-tests-' + [guid]::NewGuid().ToString('N'))
}
$output = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)).FullName
$fixtures = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('fufu-' + [guid]::NewGuid().ToString('N').Substring(0, 8)))).FullName

# docs/ 只在本机存在（.git/info/exclude），CI 上没有；有就强制守卫，与离线回归同一道门。
$docsDir = Join-Path $root 'docs'
if ((Test-Path -LiteralPath $docsDir) -and (Test-Path -LiteralPath (Join-Path $docsDir '.docs-check-baseline.json'))) {
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'check-docs.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'docs 守卫失败：先修 docs 违规（scripts/check-docs.ps1），不要放宽基线。' }
    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'generate-records-index.ps1') -Check
    if ($LASTEXITCODE -ne 0) { throw '记录索引过期：运行 pwsh scripts/generate-records-index.ps1' }
}

$projects = [regex]::Matches((Get-Content (Join-Path $root 'FuFuCode.sln') -Raw),
    '"(tests\\[^"\r\n]+\.csproj)"') | ForEach-Object { Join-Path $root $_.Groups[1].Value }
$known = @($projects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) })
foreach ($name in $Suite) {
    if ($name -notin $known) { throw "Not an offline suite: $name" }
}

if (!$NoBuild) {
    $buildArgs = if ($ArtifactsPath) { @('--artifacts-path', $ArtifactsPath) } else { @() }
    & dotnet build (Join-Path $root 'FuFuCode.sln') -c $Configuration --nologo -m:1 @buildArgs *> (Join-Path $output 'build.log')
    if ($LASTEXITCODE -ne 0) { throw "Build failed; see $output/build.log" }
}

# A global.json SDK path is not used by a standalone apphost or by fixtures built outside the repo.
$dotnetRoot = & dotnet msbuild (Join-Path $root 'src/FuFuCode.Cli/FuFuCode.Cli.csproj') -nologo -getProperty:NetCoreRoot
if ($LASTEXITCODE -ne 0 -or !$dotnetRoot -or !(Test-Path -LiteralPath $dotnetRoot -PathType Container)) { throw 'Cannot locate the selected .NET SDK.' }
$arch = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToUpperInvariant()
$hostExeName = "FumoHost$(if ($IsWindows) { '.exe' })"
$hostExePath = if ($ArtifactsPath) {
    Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "bin/FuFuCode.Daemon/$($Configuration.ToLowerInvariant())/$hostExeName"
} else {
    Join-Path $root "src/FuFuCode.Daemon/bin/$Configuration/net11.0/$hostExeName"
}

$jobs = [System.Collections.Generic.List[object]]::new()
$results = [System.Collections.Generic.List[object]]::new()

foreach ($project in $projects) {
    $name = [IO.Path]::GetFileNameWithoutExtension($project)
    if ($Suite.Count -gt 0 -and $name -notin $Suite) { continue }
    [xml]$definition = Get-Content -LiteralPath $project -Raw
    $assembly = @($definition.Project.PropertyGroup.AssemblyName | Where-Object { $_ }) | Select-Object -First 1
    if (!$assembly) { $assembly = $name }
    $exe = Join-Path (Split-Path $project) "bin/$Configuration/net11.0/$assembly$(if ($IsWindows) { '.exe' })"
    if ($ArtifactsPath) {
        $exe = Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "bin/$name/$($Configuration.ToLowerInvariant())/$assembly$(if ($IsWindows) { '.exe' })"
    }
    $extraArgs = if ($name -eq 'FuFuCode.Fumo.Tests') { @('--all') } else { @() }
    $jobs.Add([pscustomobject]@{
        Suite = $name; Slug = $name; Exe = $exe; Args = $extraArgs; WorkDir = $root; IsDotNet = $true
        ForceColor = ($name -eq 'FuFuCode.Fui.Tests'); NeedsHostExe = $true
    })
}

if ($Suite.Count -eq 0) {
    if ($IsWindows) {
        $autoDevExe = if ($ArtifactsPath) {
            Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "bin/FuFuCode.AutoDev.Tests/$($Configuration.ToLowerInvariant())/FuFuCode.AutoDev.Tests.exe"
        } else {
            Join-Path $root "tests/FuFuCode.AutoDev.Tests/bin/$Configuration/net11.0/FuFuCode.AutoDev.Tests.exe"
        }
        $jobs.Add([pscustomobject]@{
            Suite = 'FuFuCode.AutoDev.Tests (--workspace)'; Slug = 'FuFuCode.AutoDev.Tests.Workspace'
            Exe = $autoDevExe; Args = @('--workspace'); WorkDir = $root; IsDotNet = $true
            ForceColor = $false; NeedsHostExe = $false
        })
    }
    $scriptSuites = @(
        @{ Name = 'ext.fufu-magpie'; Tool = 'node'; Args = @('--test', 'ext/fufu-magpie/tests/fufucode.agent.test.js'); WorkDir = $root; Probe = (Join-Path $root 'ext/fufu-magpie/tests/fufucode.agent.test.js') },
        @{ Name = 'ext.browser-extension-src'; Tool = 'bun'; Args = @('test'); WorkDir = (Join-Path $root 'ext/browser-extension-src'); Probe = (Join-Path $root 'ext/browser-extension-src/package.json') },
        @{ Name = 'packaging.archive'; Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'scripts/packaging/test-archive.ps1'); WorkDir = $root; Probe = (Join-Path $root 'scripts/packaging/test-archive.ps1') },
        @{ Name = 'packaging.collect-notices'; Tool = 'pwsh'; Args = @('-NoProfile', '-File', 'scripts/packaging/test-collect-notices.ps1'); WorkDir = $root; Probe = (Join-Path $root 'scripts/packaging/test-collect-notices.ps1') }
    )
    foreach ($entry in $scriptSuites) {
        if (!(Test-Path -LiteralPath $entry.Probe)) { continue }
        $cmd = Get-Command $entry.Tool -ErrorAction SilentlyContinue
        if (!$cmd) {
            $results.Add([pscustomobject]@{ Suite = $entry.Name; Status = 'Skipped'; Reason = "$($entry.Tool) not installed on PATH." })
            Write-Host "$($entry.Name) : Skipped ($($entry.Tool) not installed)"
            continue
        }
        $jobs.Add([pscustomobject]@{
            Suite = $entry.Name; Slug = $entry.Name; Exe = $cmd.Source; Args = $entry.Args; WorkDir = $entry.WorkDir
            IsDotNet = $false; ForceColor = $false; NeedsHostExe = $false
        })
    }
}

$resultsPath = Join-Path $output 'results.json'
$wallClock = [Diagnostics.Stopwatch]::StartNew()
if (!('FuFuCodeOfflinePipeCapture' -as [type])) {
    Add-Type -TypeDefinition @'
using System.Diagnostics;
using System.Text;

public sealed class FuFuCodeOfflinePipeCapture
{
    private readonly StringBuilder _buffer = new();

    public void Attach(Process process)
    {
        process.OutputDataReceived += (_, e) => { if (e.Data != null) { lock (_buffer) _buffer.AppendLine(e.Data); } };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) { lock (_buffer) _buffer.AppendLine(e.Data); } };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    public string Drain()
    {
        lock (_buffer) return _buffer.ToString();
    }
}
'@
}
$priority = @{
    'FuFuCode.AutoDev.Tests' = 0
    'FuFuCode.Fumo.Tests' = 1
    'FuFuCode.AutoDev.Tests (--workspace)' = 2
    'FuFuCode.App.Tests' = 3
    'FuFuCode.Fui.Tests' = 4
    'FuFuCode.Host.Tests' = 5
    'FuFuCode.Extensions.Tests' = 6
}
$queue = [System.Collections.Generic.Queue[object]]::new()
foreach ($job in ($jobs | Sort-Object { if ($priority.ContainsKey($_.Suite)) { $priority[$_.Suite] } else { 9 } })) {
    $queue.Enqueue($job)
}
$active = [System.Collections.Generic.List[object]]::new()

function Start-OfflineJob([object]$job) {
    $log = Join-Path $output "$($job.Slug).log"
    $fixtureRoot = [IO.Directory]::CreateDirectory((Join-Path $fixtures $job.Slug)).FullName
    if ($job.IsDotNet -and !(Test-Path -LiteralPath $job.Exe)) {
        [IO.File]::WriteAllText($log, "Missing apphost: $($job.Exe); build before using -NoBuild.`n")
        $results.Add([pscustomobject]@{
            Suite = $job.Suite; Status = 'Failed'; ExitCode = $null; Seconds = 0
            Log = $log; FixtureRoot = $fixtureRoot; SkippedChecks = @()
        })
        Write-Host "$($job.Suite) : Failed (missing apphost)"
        return $null
    }
    try {
        $start = [Diagnostics.ProcessStartInfo]::new($job.Exe)
        $start.WorkingDirectory = $job.WorkDir
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardInput = $job.IsDotNet
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        foreach ($arg in $job.Args) { $start.ArgumentList.Add($arg) }
        if ($job.IsDotNet) {
            $start.Environment['DOTNET_ROOT'] = $dotnetRoot
            $start.Environment["DOTNET_ROOT_$arch"] = $dotnetRoot
            $start.Environment['PATH'] = $dotnetRoot + [IO.Path]::PathSeparator + $env:PATH
            if ($job.ForceColor) {
                # These rendering fixtures exercise color terminals even when the CI runner is a dumb pipe.
                $start.Environment.Remove('NO_COLOR') | Out-Null
                $start.Environment['TERM'] = 'xterm-256color'
            }
            $start.Environment['FUFUCODE_DATA_ROOT'] = Join-Path $output "data/$($job.Slug)"
            $start.Environment['FUFUCODE_TEST_ROOT'] = $fixtureRoot
            $start.Environment['FUFUCODE_GIT_TEST_ROOT'] = $fixtureRoot
            $start.Environment['FUFUCODE_SKIP_UI_GROUP'] = '1'
            if ($job.NeedsHostExe -and (Test-Path -LiteralPath $hostExePath -PathType Leaf)) {
                $start.Environment['FUFUCODE_HOST_EXE'] = $hostExePath
            }
            foreach ($key in @('FUFUCODE_REAL_MODEL_TEST', 'FUFUCODE_REAL_PERSISTENCE_MODEL_TEST', 'FUFUCODE_TEST_SHUSHENG_API_KEY')) {
                $start.Environment.Remove($key) | Out-Null
            }
        }
        $capture = [FuFuCodeOfflinePipeCapture]::new()
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $process = [Diagnostics.Process]::Start($start)
        $capture.Attach($process)
        if ($job.IsDotNet) { $process.StandardInput.Close() }
        return [pscustomobject]@{
            Job = $job; Log = $log; FixtureRoot = $fixtureRoot; Timer = $timer
            Process = $process; Capture = $capture
        }
    } catch {
        $_ | Out-String | Set-Content -LiteralPath $log
        $results.Add([pscustomobject]@{
            Suite = $job.Suite; Status = 'Failed'; ExitCode = $null; Seconds = 0
            Log = $log; FixtureRoot = $fixtureRoot; SkippedChecks = @()
        })
        Write-Host "$($job.Suite) : Failed (start error)"
        return $null
    }
}

while ($queue.Count -gt 0 -or $active.Count -gt 0) {
    while ($queue.Count -gt 0 -and $active.Count -lt $MaxParallel) {
        $launched = Start-OfflineJob $queue.Dequeue()
        if ($launched) { $active.Add($launched) }
    }
    if ($active.Count -eq 0) { break }
    Start-Sleep -Milliseconds 150
    for ($i = $active.Count - 1; $i -ge 0; $i--) {
        $entry = $active[$i]
        $timedOut = !$entry.Process.HasExited -and ($entry.Timer.Elapsed.TotalSeconds -ge $TimeoutSeconds)
        if (!$entry.Process.HasExited -and !$timedOut) { continue }
        $status = 'Failed'
        $exitCode = $null
        try {
            if ($timedOut) {
                $entry.Process.Kill($true)
                $entry.Process.WaitForExit()
                $status = 'TimedOut'
            } else {
                $entry.Process.WaitForExit(1000) | Out-Null
            }
            try { $entry.Process.CancelOutputRead() } catch {}
            try { $entry.Process.CancelErrorRead() } catch {}
            $exitCode = $entry.Process.ExitCode
            [IO.File]::WriteAllText($entry.Log, $entry.Capture.Drain())
            if (!$timedOut -and $exitCode -eq 0) { $status = 'Passed' }
        } catch {
            $_ | Out-String | Add-Content -LiteralPath $entry.Log
        } finally {
            $entry.Process.Dispose()
        }
        $elapsed = [math]::Round($entry.Timer.Elapsed.TotalSeconds, 2)
        $results.Add([pscustomobject]@{
            Suite = $entry.Job.Suite; Status = $status; ExitCode = $exitCode
            Seconds = $elapsed; Log = $entry.Log; FixtureRoot = $entry.FixtureRoot
            SkippedChecks = @(Select-String -LiteralPath $entry.Log -Pattern '^\s*SKIP' | ForEach-Object { $_.Line })
        })
        Write-Host "$($entry.Job.Suite) : $status (exit $exitCode, ${elapsed}s)"
        ConvertTo-Json -InputObject @($results.ToArray()) -Depth 5 | Set-Content $resultsPath
        $active.RemoveAt($i)
    }
}

ConvertTo-Json -InputObject @($results.ToArray()) -Depth 5 | Set-Content $resultsPath
$results | Group-Object Status | Format-Table Name, Count
Write-Host ("Total wall time: {0}s" -f [math]::Round($wallClock.Elapsed.TotalSeconds, 2))
Write-Host "Evidence: $output"
if (@($results | Where-Object { $_.Status -in @('Failed', 'TimedOut') }).Count -gt 0) { exit 1 }
