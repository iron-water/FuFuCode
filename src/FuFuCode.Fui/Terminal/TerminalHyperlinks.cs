namespace FuFuCode.Fui;

// Hyperlinks are metadata until the terminal painter runs. The visible text never carries OSC bytes,
// so wrapping and width calculations cannot split an escape sequence.
internal sealed class TuiHyperlinkPolicy
{
    private const string Osc8 = "\x1b]8;;";
    private const string St = "\x1b\\";

    private TuiHyperlinkPolicy(bool enabled) => Enabled = enabled;

    internal bool Enabled { get; }
    internal static TuiHyperlinkPolicy Disabled { get; } = new(false);
    internal static TuiHyperlinkPolicy FromEnabled(bool enabled) =>
        enabled ? new(true) : Disabled;

    internal static TuiHyperlinkPolicy FromEnvironment() => Resolve(
        Environment.GetEnvironmentVariable("FUI_HYPERLINKS"),
        Environment.GetEnvironmentVariable("NO_COLOR") is not null,
        DetectCapability(
            Environment.GetEnvironmentVariable("WT_SESSION"),
            Environment.GetEnvironmentVariable("TERM_PROGRAM"),
            Environment.GetEnvironmentVariable("TERM")));

    internal static TuiHyperlinkPolicy Resolve(string? mode, bool noColor, bool terminalSupportsLinks)
    {
        if (noColor) return Disabled;
        return mode?.Trim().ToLowerInvariant() switch
        {
            "off" => Disabled,
            "on" or "always" => new(true),
            _ => terminalSupportsLinks ? new(true) : Disabled
        };
    }

    internal static bool DetectCapability(string? windowsTerminal, string? termProgram, string? term)
    {
        if (!string.IsNullOrEmpty(windowsTerminal)) return true;
        var program = termProgram?.Trim().ToLowerInvariant();
        if (program is "windows_terminal" or "windows-terminal" or "vscode" or "wezterm" or "kitty" or "ghostty" or
            "iterm.app" or "iterm2" or "alacritty" or "warpterminal" or "rio" or "tabby" or "hyper") return true;
        var value = term?.Trim().ToLowerInvariant();
        return value is not null && (value.Contains("kitty", StringComparison.Ordinal) ||
            value.Contains("wezterm", StringComparison.Ordinal) ||
            value.Contains("ghostty", StringComparison.Ordinal));
    }

    internal string Wrap(string visible, string? target)
    {
        visible = TerminalText.Clean(visible);
        if (!Enabled || string.IsNullOrWhiteSpace(target) || HasControl(target)) return visible;
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri)) return visible;
        string oscTarget;
        if (uri.Scheme is "http" or "https")
        {
            oscTarget = uri.AbsoluteUri;
        }
        else if (IsSafeLocalFileUri(target) && !FuiFileLinks.IsShellUnsafeLocalFileUri(target))
        {
            // Strip #L... line fragments for terminal OSC 8 compatibility; FUI's own click handler keeps the full link.
            // Shell-unsafe executables/scripts (.exe/.bat/.ps1/.js etc.) intentionally omit OSC 8 so terminal Ctrl+Click
            // cannot bypass FUI's safe reveal/editor routing.
            oscTarget = uri.GetLeftPart(UriPartial.Path);
        }
        else
        {
            return visible;
        }
        if (HasControl(oscTarget)) return visible;
        return Osc8 + oscTarget + St + visible + Osc8 + St;
    }

    internal static bool IsSafeUrl(string? target)
    {
        if (string.IsNullOrWhiteSpace(target) || HasControl(target)) return false;
        return Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
    }

    internal static bool IsSafeLocalFileUri(string? target)
    {
        if (string.IsNullOrWhiteSpace(target) || HasControl(target)) return false;
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || !uri.IsFile || uri.IsUnc) return false;
        return string.IsNullOrEmpty(uri.Host) || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasControl(string value) =>
        value.Any(ch => char.IsControl(ch) || ch is '\u009b' or '\u009d' or '\u0090' or '\u0098' or '\u009e' or '\u009f');
}
