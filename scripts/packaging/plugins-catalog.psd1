@{
    Schema = 1
    HostStripPatterns = @(
        'FuFuCode.Core.*'
        'FuFuCode.AutoDev.*'
        'FuFuCode.Store.*'
        'FuFuCode.Fumo.*'
        'FuFuCode.Imaging.*'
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
            BundledInNativeSetup = $true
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
            Id = 'tool.antifufu'
            Project = 'ext/antifufu/FuFuCode.Extensions.AntiFuFu.csproj'
            Dll = 'FuFuCode.Extensions.AntiFuFu.dll'
            StageSubdir = 'ext/tool.antifufu'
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
            Id = 'sidebar.sessions'
            Project = 'ext/sidebar-sessions/Core/FuFuCode.Extensions.SidebarSessions.csproj'
            Dll = 'FuFuCode.Extensions.SidebarSessions.dll'
            ExtraProjects = @('ext/sidebar-sessions/Avalonia/FuFuCode.Extensions.SidebarSessions.Avalonia.csproj')
            ExtraDlls = @('FuFuCode.Extensions.SidebarSessions.Avalonia.dll')
            StageSubdir = 'ext/sidebar.sessions'
            BundledInNativeSetup = $true
            AlsoDistZip = $true
            Keep = @()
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
            Id = 'island.token-meter'
            Project = 'ext/island-token-meter/FuFuCode.Extensions.IslandTokenMeter.csproj'
            Dll = 'FuFuCode.Extensions.IslandTokenMeter.dll'
            StageSubdir = 'ext/island.token-meter'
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
