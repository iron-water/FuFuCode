using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace FuFuCode.Core;

/// <summary>
/// Linux 平台凭据存储（遵循 3.0 决策 #2）：
/// - 桌面会话且安装 <c>secret-tool</c>（libsecret / FreeDesktop Secret Service）时优先写入系统密钥环（通过 stdin 传密钥，不经 argv）；
/// - SSH / 无头 / WSL / 密钥环锁定或未安装 <c>secret-tool</c> 时自动回退至 <c>&lt;dataRoot&gt;/credentials.json</c>（0700 目录 + 0600 原子落盘 + 文件锁串行）；
/// - 最终未命中时回落至进程环境变量。
/// </summary>
public sealed class LinuxCredentialStore : ICredentialStore
{
    private const string SecretServiceName = "fufucode-endpoint";
    private const int SecretToolTimeoutMs = 3000;

    private readonly string _dataRoot;
    private readonly string _filePath;
    private readonly string _lockPath;
    private readonly ICredentialResolver _fallback;
    private readonly bool _allowSecretService;

    public LinuxCredentialStore(AppDataLayout? layout = null, ICredentialResolver? fallback = null, bool allowSecretService = true)
    {
        _dataRoot = (layout ?? new AppDataLayout()).Root;
        _filePath = Path.Combine(_dataRoot, "credentials.json");
        _lockPath = Path.Combine(_dataRoot, "credentials.lock");
        _fallback = fallback ?? new EnvironmentCredentialResolver();
        _allowSecretService = allowSecretService;
    }

    public static bool IsSecretServiceAvailable()
    {
        if (OperatingSystem.IsWindows()) return false;
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
            return false;
        return FindExecutableInPath("secret-tool") is not null;
    }

    public static string DescribeActiveBackend() =>
        IsSecretServiceAvailable()
            ? "Secret Service (libsecret)"
            : "本地受保护凭据文件 (0600)";

    public async ValueTask<string?> ResolveAsync(string environmentVariable, CancellationToken cancellationToken = default)
    {
        var name = ValidateName(environmentVariable);
        cancellationToken.ThrowIfCancellationRequested();

        if (_allowSecretService && TryLookupSecretService(name) is { Length: > 0 } fromKeyring)
            return fromKeyring;

        var fromFile = ReadFromLocalFile(name);
        if (!string.IsNullOrWhiteSpace(fromFile))
            return fromFile;

        return await _fallback.ResolveAsync(name, cancellationToken).ConfigureAwait(false);
    }

    public void Save(string environmentVariable, string password)
    {
        var name = ValidateName(environmentVariable);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        if (_allowSecretService && TryStoreSecretService(name, password))
        {
            // 成功写入系统密钥环后清理可能残留的本地文件副本。
            TryDeleteFromLocalFile(name);
            return;
        }

        MutateLocalFile(map => map[name] = password);
    }

    public void Delete(string environmentVariable)
    {
        var name = ValidateName(environmentVariable);
        if (_allowSecretService)
            TryClearSecretService(name);
        TryDeleteFromLocalFile(name);
    }

    public IReadOnlyList<string> ListNames()
    {
        var map = ReadAllLocalFile();
        return map.Keys.Order(StringComparer.Ordinal).ToArray();
    }

    private static string ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!(char.IsAsciiLetter(name[0]) || name[0] == '_') ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ArgumentException("Invalid credential name.", nameof(name));
        return name;
    }

    private static string? TryLookupSecretService(string name)
    {
        if (!IsSecretServiceAvailable()) return null;
        var tool = FindExecutableInPath("secret-tool");
        if (tool is null) return null;
        try
        {
            var psi = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            psi.ArgumentList.Add("lookup");
            psi.ArgumentList.Add("service");
            psi.ArgumentList.Add(SecretServiceName);
            psi.ArgumentList.Add("account");
            psi.ArgumentList.Add(name);
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            proc.StandardInput.Close();
            var outputTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(SecretToolTimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            if (proc.ExitCode != 0) return null;
            var value = outputTask.GetAwaiter().GetResult().TrimEnd('\r', '\n');
            return value.Length > 0 ? value : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryStoreSecretService(string name, string secret)
    {
        if (!IsSecretServiceAvailable()) return false;
        var tool = FindExecutableInPath("secret-tool");
        if (tool is null) return false;
        try
        {
            var psi = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("store");
            psi.ArgumentList.Add($"--label=FuFuCode: {name}");
            psi.ArgumentList.Add("service");
            psi.ArgumentList.Add(SecretServiceName);
            psi.ArgumentList.Add("account");
            psi.ArgumentList.Add(name);
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.StandardInput.Write(secret);
            proc.StandardInput.Flush();
            proc.StandardInput.Close();
            if (!proc.WaitForExit(SecretToolTimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TryClearSecretService(string name)
    {
        if (!IsSecretServiceAvailable()) return;
        var tool = FindExecutableInPath("secret-tool");
        if (tool is null) return;
        try
        {
            var psi = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("clear");
            psi.ArgumentList.Add("service");
            psi.ArgumentList.Add(SecretServiceName);
            psi.ArgumentList.Add("account");
            psi.ArgumentList.Add(name);
            using var proc = Process.Start(psi);
            if (proc is null) return;
            proc.StandardInput.Close();
            if (!proc.WaitForExit(SecretToolTimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch (Exception) { }
    }

    private string? ReadFromLocalFile(string name)
    {
        var map = ReadAllLocalFile();
        return map.TryGetValue(name, out var value) ? value : null;
    }

    private Dictionary<string, string> ReadAllLocalFile()
    {
        if (!File.Exists(_filePath)) return new(StringComparer.Ordinal);
        try
        {
            var raw = File.ReadAllBytes(_filePath);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(raw);
            return parsed is null
                ? new(StringComparer.Ordinal)
                : new Dictionary<string, string>(parsed, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    private void TryDeleteFromLocalFile(string name)
    {
        if (!File.Exists(_filePath)) return;
        try
        {
            MutateLocalFile(map => map.Remove(name));
        }
        catch (Exception) { }
    }

    private void MutateLocalFile(Action<Dictionary<string, string>> mutate)
    {
        PlatformFs.EnsurePrivateDirectory(_dataRoot);
        using var lockStream = AcquireLock();
        var map = ReadAllLocalFile();
        mutate(map);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(map, new JsonSerializerOptions { WriteIndented = true });
        PlatformFs.WritePrivateBytesAtomic(_filePath, bytes);
    }

    private FileStream AcquireLock()
    {
        var deadline = Environment.TickCount64 + 5000;
        while (true)
        {
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = PlatformFs.PrivateFileMode;
                return new FileStream(_lockPath, options);
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(20);
            }
        }
    }

    private static string? FindExecutableInPath(string command)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVar)) return null;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var full = Path.Combine(dir.Trim(), command);
                if (PlatformFs.IsExecutableFile(full)) return full;
            }
            catch (ArgumentException) { }
        }
        return null;
    }
}
