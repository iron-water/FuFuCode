@{
    Schema = 1
    HostStripPatterns = @(
        'FuFuCode.Core.*'
        'FuFuCode.AutoDev.*'
        'FuFuCode.Store.*'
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
        'Microsoft.Web.WebView2.*'
        'WebView2Loader.dll'
        'SQLitePCLRaw.*'
    )
    Plugins = @(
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
            Id = 'automation.cron'
            Project = 'ext/cron/FuFuCode.Extensions.CronSchedules.csproj'
            Dll = 'FuFuCode.Extensions.CronSchedules.dll'
            StageSubdir = 'ext/automation.cron'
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
            Id = 'diagram.plantuml'
            Project = 'ext/diagram-plantuml/FuFuCode.Extensions.DiagramPlantUml.csproj'
            Dll = 'FuFuCode.Extensions.DiagramPlantUml.dll'
            StageSubdir = 'ext/diagram.plantuml'
            BundledInNativeSetup = $true
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'diagram.drawio'
            Project = 'ext/diagram-drawio/FuFuCode.Extensions.DiagramDrawio.csproj'
            Dll = 'FuFuCode.Extensions.DiagramDrawio.dll'
            StageSubdir = 'ext/diagram.drawio'
            BundledInNativeSetup = $true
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
            BundledInNativeSetup = $true
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'sidebar.context'
            Project = 'ext/sidebar-context/FuFuCode.Extensions.SidebarContext.csproj'
            Dll = 'FuFuCode.Extensions.SidebarContext.dll'
            StageSubdir = 'ext/sidebar.context'
            BundledInNativeSetup = $true
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'sidebar.plan'
            Project = 'ext/sidebar-plan/FuFuCode.Extensions.SidebarPlan.csproj'
            Dll = 'FuFuCode.Extensions.SidebarPlan.dll'
            StageSubdir = 'ext/sidebar.plan'
            BundledInNativeSetup = $true
            AlsoDistZip = $true
            Keep = @()
        }
        @{
            Id = 'sidebar.jobs'
            Project = 'ext/sidebar-jobs/FuFuCode.Extensions.SidebarJobs.csproj'
            Dll = 'FuFuCode.Extensions.SidebarJobs.dll'
            StageSubdir = 'ext/sidebar.jobs'
            BundledInNativeSetup = $true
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
            BundledInNativeSetup = $true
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
