using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.CronSchedules;

public sealed class WorkbenchScheduleStore : IScheduleStore
{
    // 继续写入原有的 PascalCase 文件；也接受宿主 RPC 的 camelCase 字段和成员枚举名。
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };
    private readonly string _path;
    private readonly string _mutexName;
    public IReadOnlyList<ScheduledTaskItem> Tasks { get; private set; } = [];
    public string? LoadError { get; private set; }

    public WorkbenchScheduleStore(string root)
    {
        _path = Path.Combine(root, "scheduled-tasks.json");
        _mutexName = "FuFuCodeSchedules-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(_path).ToUpperInvariant())));
        Reload();
    }

    public void Reload() => Locked(Read);

    private void Read()
    {
        try
        {
            ScheduledTaskItem[] tasks = File.Exists(_path)
                ? JsonSerializer.Deserialize<ScheduledTaskItem[]>(File.ReadAllText(_path), Json) ?? []
                : [];
            CheckIds(tasks);
            Tasks = tasks;
            LoadError = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // 已删除或损坏的计划不能从旧快照中复活。
            Tasks = [];
            LoadError = error.Message;
        }
    }

    private static void CheckIds(IReadOnlyList<ScheduledTaskItem> tasks)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var task in tasks)
            if (task is null || string.IsNullOrWhiteSpace(task.Id) || !ids.Add(task.Id))
                throw new JsonException("计划任务 ID 不能为空或重复。");
    }

    public void Save(IReadOnlyList<ScheduledTaskItem> tasks) => Mutate(_ => tasks);

    private void Write(IReadOnlyList<ScheduledTaskItem> tasks)
    {
        CheckIds(tasks);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(tasks, Json));
            File.Move(temporary, _path, true);
            Tasks = tasks;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private void Locked(Action action, bool skipIfBusy = false)
    {
        using var mutex = new Mutex(false, _mutexName);
        try { if (!mutex.WaitOne(skipIfBusy ? 0 : Timeout.Infinite)) return; }
        catch (AbandonedMutexException) { }
        try { action(); }
        finally { mutex.ReleaseMutex(); }
    }

    public bool TryClaim(string id, string state)
    {
        var claimed = false;
        Locked(() =>
        {
            Read();
            if (!Tasks.Any(t => t.Id == id && t.State == "pending")) return;
            Write(Tasks.Select(t => t.Id == id ? t with { State = state } : t).ToArray());
            claimed = true;
        }, skipIfBusy: true);
        return claimed;
    }

    public void Update(string id, Func<ScheduledTaskItem, ScheduledTaskItem> edit) =>
        Mutate(tasks => tasks.Select(t => t.Id == id ? edit(t) : t).ToArray());

    public void Mutate(Func<IReadOnlyList<ScheduledTaskItem>, IReadOnlyList<ScheduledTaskItem>> edit) => Locked(() =>
    {
        Read();
        if (LoadError is not null) throw new InvalidOperationException("计划任务文件不可覆盖：" + LoadError);
        Write(edit(Tasks));
    });
}
