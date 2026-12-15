using System;
using System.IO;

namespace FuFuCode.App.Integration;

internal static class SessionDeepLink
{
    internal static string Create(string sessionId, string projectPath)
    {
        if (!Guid.TryParse(sessionId, out _)) throw new ArgumentException("Invalid session ID.");
        if (!Path.IsPathFullyQualified(projectPath)) throw new ArgumentException("Absolute project path required.");
        return $"{ProductLinks.SessionScheme}://session/{sessionId}?project={Uri.EscapeDataString(Path.GetFullPath(projectPath))}";
    }

    // 团队收件箱是窗口级入口，不应把发送者误当成本窗口项目里的普通对话。
    internal static string CreateInbox(string team, string member)
    {
        if (!Guid.TryParse(team, out _) || !Guid.TryParse(member, out _)) throw new ArgumentException("Invalid team inbox target.");
        return $"{ProductLinks.SessionScheme}://inbox/{team}/{member}";
    }

    internal static bool TryParseInbox(string value, out string team, out string member)
    {
        team = member = string.Empty;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != ProductLinks.SessionScheme ||
            uri.Host != "inbox" || uri.UserInfo.Length > 0 || !uri.IsDefaultPort || uri.Fragment.Length > 0 ||
            uri.Query.Length > 0 || uri.AbsolutePath.Split('/') is not ["", var id, var sender] ||
            !Guid.TryParse(id, out _) || !Guid.TryParse(sender, out _)) return false;
        team = id;
        member = sender;
        return true;
    }

    internal static bool TryParse(string value, out string? session, out string? project)
    {
        session = project = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != ProductLinks.SessionScheme ||
            uri.Host != "session" || uri.UserInfo.Length > 0 || !uri.IsDefaultPort || uri.Fragment.Length > 0 ||
            !Guid.TryParse(uri.AbsolutePath.Trim('/'), out _) ||
            !uri.Query.StartsWith("?project=", StringComparison.Ordinal) || uri.Query.Contains('&')) return false;
        var path = Uri.UnescapeDataString(uri.Query[9..]);
        if (!Path.IsPathFullyQualified(path) || path.Contains('\0') || path.StartsWith("\\\\", StringComparison.Ordinal)) return false;
        try { project = Path.GetFullPath(path); }
        catch (ArgumentException) { return false; }
        session = uri.AbsolutePath.Trim('/');
        return true;
    }
}
