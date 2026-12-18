@{
    # Docs-only changes run scripts/check-docs.ps1 and 0 .NET builds/tests.
    DocsOnlyGlobs = @(
        'docs/**',
        '*.md',
        'AGENTS.md',
        'CLAUDE.md',
        'GEMINI.md',
        '.gitignore',
        '.gitattributes',
        'LICENSE*'
    )

    # Repo-wide build/dependency changes: T0 runs a fast smoke set, T1 (-Impact) escalates to T2 (-Full).
    GlobalEscalationGlobs = @(
        'FuFuCode.sln',
        'Directory.Build.props',
        'Directory.Build.targets',
        'Directory.Packages.props',
        'global.json',
        'build/**',
        'scripts/test.ps1',
        'scripts/test-map.psd1',
        'scripts/test-offline.ps1'
    )

    # Ordered path rules; every matching rule contributes its suites/scripts (deduplicated).
    Rules = @(
        @{
            Name = 'fumo-kernel-core'
            Globs = @('src/FuFuCode.Fumo.Kernel/Kernel/Capabilities*', 'src/FuFuCode.Fumo.Kernel/Kernel/PureTypes*', 'src/FuFuCode.App.Abstractions/**')
            EscalateToFull = $true
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('kernel', 'microkernel', 'contracts'); ImpactTags = @('fast') }
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:protocol:'); ImpactCases = @('arch', 'daemon:protocol:') }
            )
        }
        @{
            Name = 'fumo-permissions-elevation'
            Globs = @('src/FuFuCode.Fumo.Kernel/Kernel/Permission*', 'src/FuFuCode.Fumo.Kernel/Kernel/ModelAuthority*', 'src/FuFuCode.Fumo/Security/**', 'src/FuFuCode.Fumo/Primitives/AskUser*', 'src/FuFuCode.Core/Approvals/**', 'src/FuFuCode.Core/Backend/Permission*', 'src/FuFuCode.Core/Backend/CapabilityRegistry*')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('permission-governance', 'permission-locks', 'elevation', 'kernel-locks', 'team-grants'); ImpactCases = @('permission-governance', 'permission-locks', 'elevation', 'kernel-locks', 'team-grants', 'security') }
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:elevation:', 'daemon:surface: ui.*'); ImpactCases = @('daemon:elevation:', 'daemon:surface: ui.*', 'daemon:approval:') }
            )
        }
        @{
            Name = 'fumo-kernel'
            Globs = @('src/FuFuCode.Fumo.Kernel/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('kernel', 'microkernel', 'kernel-events', 'kernel-inbound', 'inbound-wake', 'scheduler', 'services'); ImpactTags = @('fast') }
            )
        }
        @{
            Name = 'fumo-protocols'
            Globs = @('src/FuFuCode.Fumo.Protocols/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('protocols', 'sse', 'contracts', 'catalog'); ImpactCases = @('protocols', 'sse', 'contracts', 'catalog', 'streaming', 'loop', '12', '16') }
            )
        }
        @{
            Name = 'fumo-scripting'
            Globs = @('src/FuFuCode.Fumo.Scripting/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('scripts', 'csharp', 'sources'); ImpactCases = @('scripts', 'csharp', 'sources', 'team-grants') }
            )
        }
        @{
            Name = 'fumo-workspace'
            Globs = @('src/FuFuCode.Fumo/Workspace/**', 'vendor/FuFuReFS/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastCases = @('workspace-batch', 'logical-workspace'); ImpactCases = @('workspace-batch', 'logical-workspace', 'gitsnapshot', 'checkpoint-backend') }
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:labmen: workspace'); ImpactCases = @('daemon:labmen: workspace', 'daemon:labmen: interrupted export'); Workspace = $true }
            )
        }
        @{
            Name = 'fumo-library'
            Globs = @('src/FuFuCode.Fumo/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastTags = @('fast'); ImpactCases = @('grep', 'output', '19', 'shell', 'context', 'sandbox', 'gitsnapshot', 'checkpoint-backend', 'security') }
            )
        }
        @{
            Name = 'labmen-daemon'
            Globs = @('src/FuFuCode.Daemon/Labmen/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:labmen: deterministic simulation', 'daemon:labmen: store and tools', 'daemon:labmen: conversation hooks', 'daemon:labmen: shared topology', 'daemon:labmen: team frame wire'); ImpactCases = @('daemon:labmen:') }
            )
        }
        @{
            Name = 'browser-relay'
            Globs = @('src/FuFuCode.Core/BrowserRelay/**', 'src/FuFuCode.Daemon/HostBrowserRelayService*', 'src/FuFuCode.Core/Extensions/Host/ExternalBrowserBridge*')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:h7:'); ImpactCases = @('browser-relay', 'daemon:h7') }
                @{ Project = 'FuFuCode.Extensions.Tests'; FastCases = @('browser-use'); ImpactCases = @('browser-use') }
            )
        }
        @{
            Name = 'daemon-general'
            Globs = @('src/FuFuCode.Daemon/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:protocol:', 'daemon:endpoint:', 'daemon:handshake:', 'daemon:labmen: deterministic simulation'); ImpactCases = @('arch', 'daemon') }
            )
        }
        @{
            Name = 'core-general'
            Globs = @('src/FuFuCode.Core/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('history', 'attention', 'review-fixes', 'arch', 'daemon:protocol:', 'daemon:surface: ui.*'); ImpactCases = @('history', 'claude-import', 'adoption', 'attention', 'review-fixes', 'a13', 'settings', 'arch', 'daemon:protocol:', 'daemon:remote:', 'daemon:surface:') }
            )
        }
        @{
            Name = 'cli'
            Globs = @('src/FuFuCode.Cli/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('cli-update', 'daemon:closure-cli:'); ImpactCases = @('cli', 'cli-update', 'daemon:closure-cli:', 'daemon:labmen: CLI and MCP') }
            )
        }
        @{
            Name = 'fui'
            Globs = @('src/FuFuCode.Fui/**', 'src/FuFuCode.Imaging/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fui.Tests'; FastTags = @('fast'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'app'
            Globs = @('src/FuFuCode.App/**', 'src/FuFuCode.App.ExtensionUi/**')
            Suites = @(
                @{ Project = 'FuFuCode.App.Tests'; FastCases = @('labmen', 'streaming-rebuilder', 'dock-interaction', 'timeline-history'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'ext-browser-src'
            Globs = @('ext/browser-extension-src/**', 'ext/browser-extension-mv3/**')
            Scripts = @('ext.browser-extension-src')
        }
        @{
            Name = 'ext-magpie'
            Globs = @('ext/fufu-magpie/**')
            Scripts = @('ext.fufu-magpie')
        }
        @{
            Name = 'ext-dotnet'
            Globs = @('ext/**')
            Suites = @(
                @{ Project = 'FuFuCode.Extensions.Tests'; FastCases = @('capabilities', 'browser-use', 'antifufu', 'sidebar'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'web'
            Globs = @('src/web/**')
            Scripts = @('src.web')
        }
        @{
            Name = 'packaging'
            Globs = @('scripts/packaging/**')
            Scripts = @('packaging.archive', 'packaging.plugin-staging', 'packaging.collect-notices')
        }
        # Direct test edits run that suite cleanly.
        @{
            Name = 'tests-fumo'
            Globs = @('tests/FuFuCode.Fumo.Tests/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fumo.Tests'; FastTags = @('fast'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'tests-host'
            Globs = @('tests/FuFuCode.Host.Tests/Workspace*.cs')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:labmen: workspace'); Workspace = $true }
            )
        }
        @{
            Name = 'tests-host-general'
            Globs = @('tests/FuFuCode.Host.Tests/**')
            Suites = @(
                @{ Project = 'FuFuCode.Host.Tests'; FastCases = @('daemon:labmen: deterministic simulation', 'daemon:protocol:', 'arch'); ImpactCases = @('daemon', 'arch', 'history', 'attention', 'review-fixes', 'settings', 'browser-relay') }
            )
        }
        @{
            Name = 'tests-fui'
            Globs = @('tests/FuFuCode.Fui.Tests/**')
            Suites = @(
                @{ Project = 'FuFuCode.Fui.Tests'; FastTags = @('fast'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'tests-app'
            Globs = @('tests/FuFuCode.App.Tests/**')
            Suites = @(
                @{ Project = 'FuFuCode.App.Tests'; FastTags = @('fast', 'heavy'); ImpactTags = @('fast', 'heavy') }
            )
        }
        @{
            Name = 'tests-ext'
            Globs = @('tests/FuFuCode.Extensions.Tests/**')
            Suites = @(
                @{ Project = 'FuFuCode.Extensions.Tests'; FastTags = @('fast', 'heavy'); ImpactTags = @('fast', 'heavy') }
            )
        }
    )
}
