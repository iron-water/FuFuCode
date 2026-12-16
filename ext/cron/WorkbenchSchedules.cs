using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Linq;
using System.Threading;
using System.Security.Cryptography;
using System.Text;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.CronSchedules;

public sealed class WorkbenchScheduleStore : IScheduleStore
{
    private readonly string _path;
    public IReadOnlyList<ScheduledTaskItem> Tasks { get; private set; } = Array.Empty<ScheduledTaskItem>();
    public string? LoadError { get; private set; }
    public WorkbenchScheduleStore(string root)
    {
        _path = Path.Combine(root, "scheduled-tasks.json");
        Reload();
    }
    public void Reload()
    {
        LoadError = null;
        try { if (File.Exists(_path)) Tasks = JsonSerializer.Deserialize<List<ScheduledTaskItem>>(File.ReadAllText(_path)) ?? new(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { LoadError = error.Message; }
    }
    public void Save(IReadOnlyList<ScheduledTaskItem> tasks)
    {
        if (LoadError is not null) throw new InvalidOperationException("计划任务文件不可覆盖：" + LoadError);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            var json = JsonSerializer.Serialize(tasks, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(temporary, json);
            File.Move(temporary, _path, true);
            Tasks = tasks;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private FileStream? TryAcquireLock(bool wait)
    {
        var dir = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(dir);
        var lockPath = _path + ".lock";
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (wait)
            {
                Thread.Sleep(15);
            }
            catch (IOException)
            {
                return null;
            }
        }
    }
    public bool TryClaim(string id, string state)
    {
        using var fileLock = TryAcquireLock(wait: false);
        if (fileLock is null) return false;
        Reload();
        if (!Tasks.Any(t => t.Id == id && t.State == "pending")) return false;
        Save(Tasks.Select(t => t.Id == id ? t with { State = state } : t).ToArray());
        return true;
    }
    public void Update(string id, Func<ScheduledTaskItem, ScheduledTaskItem> edit) =>
        Mutate(tasks => tasks.Select(t => t.Id == id ? edit(t) : t).ToArray());
    public void Mutate(Func<IReadOnlyList<ScheduledTaskItem>, IReadOnlyList<ScheduledTaskItem>> edit)
    {
        using var fileLock = TryAcquireLock(wait: true);
        Reload();
        Save(edit(Tasks));
    }
}
