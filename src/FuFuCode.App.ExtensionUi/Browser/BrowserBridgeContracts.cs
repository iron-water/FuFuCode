using System;
using System.Collections.Generic;

namespace FuFuCode.App.Features.BrowserExperience
{
    public readonly record struct BrowserSettingsGate(bool AgentControlAllowed, bool FullCdpAllowed)
    {
        public static BrowserSettingsGate Disabled => new(false, false);
    }

    public sealed record BrowserApprovalRequest(string Action, string Host, string Address);
}

namespace FuFuCode.App.Features.ExternalBrowser
{
    /// <summary>外部浏览器扩展与桌面插件网关之间的状态快照。</summary>
    public sealed record ExternalBrowserBridgeStatus(
        bool Running, int Port, bool Connected, DateTimeOffset? LastSeenUtc, string? LastError)
    {
        public string? ClientId { get; init; }
        public string? BrowserName { get; init; }
        public string? BrowserVersion { get; init; }
        public string? ActiveUrl { get; init; }
        public int TabCount { get; init; }
        public IReadOnlyList<string> Capabilities { get; init; } = Array.Empty<string>();
        public bool HandshakeComplete { get; init; }

        public static ExternalBrowserBridgeStatus Stopped(string? error = null) =>
            new(false, 0, false, null, error);
    }

    public sealed record ExternalBrowserPageReference(string Title, string Url, string Content, string? Selector);
}
