using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace FuFuCode.Core.Extensions;

/// <summary>
/// 一个扩展一个可回收加载上下文。程序集经流加载，不锁载荷文件，部署可以原地覆盖。
/// 宿主已加载的程序集（Core、Fumo、Avalonia 等）始终取宿主那份，保证类型同一。
/// </summary>
internal sealed class ExtensionLoadContext(string id, string directory) : AssemblyLoadContext("ext:" + id, isCollectible: true)
{
    public Assembly LoadFile(string fileName)
    {
        var path = ExtensionPathGuard.Within(directory, ExtensionPathGuard.Segment(fileName));
        if (!File.Exists(path)) throw new FileNotFoundException("扩展程序集不存在。", path);
        var name = Path.GetFileNameWithoutExtension(path);
        if (Assemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase)) is { } loaded)
            return loaded;
        using var stream = File.OpenRead(path);
        return LoadFromStream(stream);
    }

    protected override Assembly? Load(AssemblyName name)
    {
        if (string.IsNullOrWhiteSpace(name.Name)) return null;
        if (Assemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase)) is { } own)
            return own;
        if (Default.Assemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase)) is { } host)
            return host;
        var local = Path.Combine(directory, name.Name + ".dll");
        if (File.Exists(local))
        {
            using var stream = File.OpenRead(local);
            return LoadFromStream(stream);
        }
        var shared = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
        return File.Exists(shared) ? Default.LoadFromAssemblyPath(shared) : null;
    }

    /// <summary>扩展自带的原生库：目录根，再 runtimes/&lt;rid&gt;/native（跨平台支持 .dll / lib*.so / lib*.dylib）。</summary>
    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        var genericRid = OperatingSystem.IsWindows() ? $"win-{arch}"
            : OperatingSystem.IsMacOS() ? $"osx-{arch}"
            : $"linux-{arch}";

        var rids = new[] { RuntimeInformation.RuntimeIdentifier, genericRid }
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var file in NativeLibraryFileNames(unmanagedDllName))
        {
            var direct = Path.Combine(directory, file);
            if (File.Exists(direct)) return LoadUnmanagedDllFromPath(direct);
            foreach (var rid in rids)
            {
                var underRid = Path.Combine(directory, "runtimes", rid, "native", file);
                if (File.Exists(underRid)) return LoadUnmanagedDllFromPath(underRid);
            }
        }
        return IntPtr.Zero;
    }

    private static IEnumerable<string> NativeLibraryFileNames(string name)
    {
        if (OperatingSystem.IsWindows())
        {
            yield return name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name : name + ".dll";
            yield break;
        }
        var ext = OperatingSystem.IsMacOS() ? ".dylib" : ".so";
        if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase) || name.Contains(".so.", StringComparison.Ordinal))
        {
            yield return name;
            if (!name.StartsWith("lib", StringComparison.Ordinal)) yield return "lib" + name;
            yield break;
        }
        yield return "lib" + name + ext;
        yield return name + ext;
        yield return name;
    }

    public IExtension CreatePart(string fileName)
    {
        var assembly = LoadFile(fileName);
        var types = assembly.GetTypes().Where(t => typeof(IExtension).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false }).ToArray();
        if (types.Length != 1)
            throw new InvalidDataException($"{fileName} 必须恰好包含一个 IExtension 实现（找到 {types.Length} 个）。");
        return (IExtension)(Activator.CreateInstance(types[0])
            ?? throw new InvalidDataException($"无法创建 {types[0].FullName}。"));
    }
}
