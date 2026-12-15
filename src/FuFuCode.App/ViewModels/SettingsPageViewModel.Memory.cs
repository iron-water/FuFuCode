namespace FuFuCode.App.ViewModels;

/// <summary>设置 → 其他 → 记忆：记忆扩展开关与 MEMORY.md 条目。</summary>
public sealed partial class SettingsPageViewModel
{
    private const string MemoryPageId = "memory";
    public bool ShowAgentMemory => SelectedCategory?.Id == MemoryPageId;
    public MemorySettingsViewModel Memory { get; } = new();

    private void AttachMemory(Context context) =>
        Memory.Attach(context.DataRoot, () => FindSettingsPageOwner(MemoryPageId),
            TogglePluginEnabledAsync, path => _ = context.OpenFolder(path));
}
