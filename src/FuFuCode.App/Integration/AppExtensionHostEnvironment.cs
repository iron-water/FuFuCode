using System;
using Avalonia.Controls;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Views;

namespace FuFuCode.App.Integration;

/// <summary>App 宿主向所有桌面扩展暴露的运行环境实现。</summary>
internal sealed class AppExtensionHostEnvironment(Func<string> dataRootAccessor) : IExtensionHostEnvironment
{
    public bool IsSelfTestMode => Program.SelfTestMode;
    public bool NativeModuleSelfTest => Program.NativeModuleSelfTest;
    public string? SelfTestDataRoot => Program.SelfTestDataRoot;
    public string DataRoot => dataRootAccessor();
    public bool DisableVisualEffects => MemoryProfile.DisableVisualEffects;
    public bool ReducedMotion => (Program.SelfTestMode && !Program.NativeMotionSelfTest) || MotionPreference.ReducedMotion;
    public bool ReduceBackgroundBrowserMemory => MemoryProfile.ReduceBackgroundBrowserMemory;
    public bool StartHostForTesting => RealSessionHost.StartHostForTesting;

    public event Action? VisualEffectsChanged
    {
        add => MemoryProfile.VisualEffectsChanged += value;
        remove => MemoryProfile.VisualEffectsChanged -= value;
    }

    public void ShowSurface(Control surface, double offsetY = -6) => SurfaceMotion.Show(surface, offsetY);
}
