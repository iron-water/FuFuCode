@{
    Schema = 1
    HostStripPatterns = @(
        'FuFuCode.Core.*'
        'FuFuCode.Fumo.*'
        'FuFuReFS.*'
        'Jint.*'
        'Acornima.*'
        'Lua.dll'
        'Microsoft.CodeAnalysis.*'
        'FuFuCode.App.*'
        'FuFuCode.App.Abstractions.*'
        'FuFuCode.App.ExtensionUi.*'
        'FuFuCode.Cli.*'
        'Avalonia.*'
        'CommunityToolkit.Mvvm.*'
        'Microsoft.Data.Sqlite.*'
        'SQLitePCLRaw.*'
    )
    Plugins = @(
        @{
            Id = 'chat.interactive-ui'
            Project = 'ext/interactive-ui/FuFuCode.Extensions.InteractiveUI.csproj'
            Dll = 'FuFuCode.Extensions.InteractiveUI.dll'
            StageSubdir = 'ext/chat.interactive-ui'
            BundledInNativeSetup = $true
            AlsoDistZip = $false
            Keep = @()
        }
        @{
            Id = 'performance.monitor'
            Project = 'ext/performance-monitor/Core/FuFuCode.Extensions.PerformanceMonitor.csproj'
            ExtraProjects = @('ext/performance-monitor/Avalonia/FuFuCode.Extensions.PerformanceMonitor.Avalonia.csproj')
            Dll = 'FuFuCode.Extensions.PerformanceMonitor.dll'
            ExtraDlls = @('FuFuCode.Extensions.PerformanceMonitor.Avalonia.dll')
            StageSubdir = 'ext/performance.monitor'
            BundledInNativeSetup = $true
            AlsoDistZip = $true
            Keep = @(
                'FuFuCode.Extensions.PerformanceMonitor.Avalonia.dll'
                'FuFuCode.Extensions.PerformanceMonitor.Avalonia.pdb'
                'FuFuCode.Extensions.PerformanceMonitor.Avalonia.deps.json'
            )
        }
        @{
            Id = 'agent.browser-use'
            Project = 'ext/browser-use/FuFuCode.Extensions.BrowserUse.csproj'
            Dll = 'FuFuCode.Extensions.BrowserUse.dll'
            StageSubdir = 'ext/agent.browser-use'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'agent.computer-use'
            Project = 'ext/computer-use/FuFuCode.Extensions.ComputerUse.csproj'
            Dll = 'FuFuCode.Extensions.ComputerUse.dll'
            StageSubdir = 'ext/agent.computer-use'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.terminal'
            Project = 'ext/terminal/FuFuCode.Extensions.Terminal.csproj'
            Dll = 'FuFuCode.Extensions.Terminal.dll'
            StageSubdir = 'ext/workspace.terminal'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'automation.cron'
            Project = 'ext/cron/FuFuCode.Extensions.CronSchedules.csproj'
            Dll = 'FuFuCode.Extensions.CronSchedules.dll'
            StageSubdir = 'ext/automation.cron'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.layerfs'
            Project = 'ext/layerfs/Core/FuFuCode.Extensions.LayerFs.csproj'
            ExtraProjects = @('ext/layerfs/Avalonia/FuFuCode.Extensions.LayerFs.Avalonia.csproj')
            Dll = 'FuFuCode.Extensions.LayerFs.dll'
            ExtraDlls = @('FuFuCode.Extensions.LayerFs.Avalonia.dll')
            StageSubdir = 'ext/workspace.layerfs'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @(
                'FuFuCode.Extensions.LayerFs.Avalonia.dll'
                'FuFuCode.Extensions.LayerFs.Avalonia.pdb'
                'FuFuCode.Extensions.LayerFs.Avalonia.deps.json'
            )
        }
        @{
            Id = 'tool.sketch'
            Project = 'ext/sketch/FuFuCode.Extensions.Sketch.csproj'
            Dll = 'FuFuCode.Extensions.Sketch.dll'
            StageSubdir = 'ext/tool.sketch'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'tool.memory'
            Project = 'ext/memory/FuFuCode.Extensions.Memory.csproj'
            Dll = 'FuFuCode.Extensions.Memory.dll'
            StageSubdir = 'ext/tool.memory'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'service.speech-synthesis'
            Project = 'ext/speech/FuFuCode.Extensions.Speech.csproj'
            Dll = 'FuFuCode.Extensions.Speech.dll'
            StageSubdir = 'ext/service.speech-synthesis'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'diagram.plantuml'
            Project = 'ext/diagram-plantuml/FuFuCode.Extensions.DiagramPlantUml.csproj'
            Dll = 'FuFuCode.Extensions.DiagramPlantUml.dll'
            StageSubdir = 'ext/diagram.plantuml'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'diagram.drawio'
            Project = 'ext/diagram-drawio/FuFuCode.Extensions.DiagramDrawio.csproj'
            Dll = 'FuFuCode.Extensions.DiagramDrawio.dll'
            StageSubdir = 'ext/diagram.drawio'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'tool.seep-reverse-lab'
            Project = 'ext/reverse-lab/FuFuCode.Extensions.ReverseLab.csproj'
            Dll = 'FuFuCode.Extensions.ReverseLab.dll'
            StageSubdir = 'ext/tool.seep-reverse-lab'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'tool.headless-ui'
            Project = 'ext/headless-ui/FuFuCode.HeadlessUi.csproj'
            Dll = 'FuFuCode.HeadlessUi.dll'
            HostProgram = $true
            StageSubdir = 'ext/tool.headless-ui'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @(
                'FuFuCode.HeadlessUi.exe'
                'FuFuCode.HeadlessUi'
                'FuFuCode.HeadlessUi.runtimeconfig.json'
                'Avalonia.Headless.dll'
            )
        }
        @{
            Id = 'sidebar.info'
            Project = 'ext/sidebar-info/FuFuCode.Extensions.SidebarInfo.csproj'
            Dll = 'FuFuCode.Extensions.SidebarInfo.dll'
            StageSubdir = 'ext/sidebar.info'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'sidebar.context'
            Project = 'ext/sidebar-context/FuFuCode.Extensions.SidebarContext.csproj'
            Dll = 'FuFuCode.Extensions.SidebarContext.dll'
            StageSubdir = 'ext/sidebar.context'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'sidebar.plan'
            Project = 'ext/sidebar-plan/FuFuCode.Extensions.SidebarPlan.csproj'
            Dll = 'FuFuCode.Extensions.SidebarPlan.dll'
            StageSubdir = 'ext/sidebar.plan'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'sidebar.agents'
            Project = 'ext/sidebar-agents/FuFuCode.Extensions.SidebarAgents.csproj'
            Dll = 'FuFuCode.Extensions.SidebarAgents.dll'
            StageSubdir = 'ext/sidebar.agents'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'sidebar.jobs'
            Project = 'ext/sidebar-jobs/FuFuCode.Extensions.SidebarJobs.csproj'
            Dll = 'FuFuCode.Extensions.SidebarJobs.dll'
            StageSubdir = 'ext/sidebar.jobs'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.changes'
            Project = 'ext/workspace-changes/Core/FuFuCode.Extensions.WorkspaceChanges.csproj'
            ExtraProjects = @('ext/workspace-changes/Avalonia/FuFuCode.Extensions.WorkspaceChanges.Avalonia.csproj')
            Dll = 'FuFuCode.Extensions.WorkspaceChanges.dll'
            ExtraDlls = @('FuFuCode.Extensions.WorkspaceChanges.Avalonia.dll')
            StageSubdir = 'ext/workspace.changes'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @(
                'FuFuCode.Extensions.WorkspaceChanges.Avalonia.dll'
                'FuFuCode.Extensions.WorkspaceChanges.Avalonia.pdb'
                'FuFuCode.Extensions.WorkspaceChanges.Avalonia.deps.json'
            )
        }
        @{
            Id = 'workspace.local-review'
            Project = 'ext/local-review/Core/FuFuCode.Extensions.LocalReview.csproj'
            ExtraProjects = @('ext/local-review/Avalonia/FuFuCode.Extensions.LocalReview.Avalonia.csproj')
            Dll = 'FuFuCode.Extensions.LocalReview.dll'
            ExtraDlls = @('FuFuCode.Extensions.LocalReview.Avalonia.dll')
            StageSubdir = 'ext/workspace.local-review'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @(
                'FuFuCode.Extensions.LocalReview.Avalonia.dll'
                'FuFuCode.Extensions.LocalReview.Avalonia.pdb'
                'FuFuCode.Extensions.LocalReview.Avalonia.deps.json'
            )
        }
        @{
            Id = 'workspace.browser'
            Project = 'ext/desktop-browser/FuFuCode.Extensions.DesktopBrowser.csproj'
            Dll = 'FuFuCode.Extensions.DesktopBrowser.dll'
            StageSubdir = 'ext/workspace.browser'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            KeepNativeRuntimes = $true
            Keep = @(
                'Microsoft.Web.WebView2.Core.dll'
                'WebView2Loader.dll'
            )
        }
        @{
            Id = 'workspace.files'
            Project = 'ext/workspace-files/FuFuCode.Extensions.WorkspaceFiles.csproj'
            Dll = 'FuFuCode.Extensions.WorkspaceFiles.dll'
            StageSubdir = 'ext/workspace.files'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.sidechat'
            Project = 'ext/sidechat/FuFuCode.Extensions.SideChat.csproj'
            Dll = 'FuFuCode.Extensions.SideChat.dll'
            StageSubdir = 'ext/workspace.sidechat'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.notifications'
            Project = 'ext/notifications/FuFuCode.Extensions.Notifications.csproj'
            Dll = 'FuFuCode.Extensions.Notifications.dll'
            StageSubdir = 'ext/workspace.notifications'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'workspace.graph-panels'
            Project = 'ext/graph-panels/FuFuCode.Extensions.GraphPanels.csproj'
            Dll = 'FuFuCode.Extensions.GraphPanels.dll'
            StageSubdir = 'ext/workspace.graph-panels'
            BundledInNativeSetup = $false
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'preview.enhanced'
            Project = 'ext/enhanced-preview.local/FuFuCode.Extensions.EnhancedPreview.csproj'
            Dll = 'FuFuCode.Extensions.EnhancedPreview.dll'
            StageSubdir = 'ext/preview.enhanced'
            BundledInNativeSetup = $false
            AlsoDistZip = $false
            LocalOnly = $true
            Keep = @()
        }
    )
}
