namespace FuFuCode.Core;

/// <summary>
/// 未显式指定时的数据根：环境变量 <c>FUFUCODE_DATA_ROOT</c> 覆盖 → <c>%LOCALAPPDATA%\FuFuCode</c>。
/// 内核与 Core 的 <c>AppDataLayout</c> 共用这一条规则。
/// </summary>
public static class FumoDataRoot
{
    public const string EnvironmentVariable = "FUFUCODE_DATA_ROOT";

    public static string Default()
    {
        var overridden = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(overridden)) return overridden;

        if (!OperatingSystem.IsWindows())
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (!string.IsNullOrWhiteSpace(xdg))
                return Path.Combine(xdg, "FuFuCode");
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(local))
            return Path.Combine(local, "FuFuCode");

        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrWhiteSpace(home))
            return Path.Combine(home, ".local", "share", "FuFuCode");

        throw new InvalidOperationException(
            $"无法确定 FuFuCode 数据根目录：请设置 {EnvironmentVariable} 或 HOME / XDG_DATA_HOME。");
    }
}
