using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FuFuCode.App.Features.SettingsExperience;

namespace FuFuCode.App.Tests;

internal static class SettingsCatalogTests
{
    public static void Run(Action<bool, string> check)
    {
        var items = SettingsNavCatalog.All;
        check(items.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() == items.Count,
            "设置导航 id 唯一");
        check(items.All(item => !string.IsNullOrWhiteSpace(item.Title) &&
                                !string.IsNullOrWhiteSpace(item.SearchTerms) &&
                                !string.IsNullOrWhiteSpace(item.Icon)),
            "设置导航条目具备标题、搜索词和图标");
        check(SettingsNavCatalog.Find(SettingsNavCatalog.DefaultCategoryId) is not null,
            "默认设置分类可以解析");
        check(items.All(item => SettingsNavCatalog.TierOrder.Contains(item.Tier)),
            "每个设置条目属于有效层级");

        static DirectoryInfo? FindRepoRoot(string start)
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "FuFuCode.sln"))) dir = dir.Parent;
            return dir;
        }

        var root = FindRepoRoot(AppContext.BaseDirectory) ?? FindRepoRoot(Environment.CurrentDirectory);
        var icons = Path.Combine(root?.FullName ?? throw new InvalidOperationException("找不到仓库根"),
            "src", "FuFuCode.App", "Styles", "Icons.axaml");
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var keys = XDocument.Load(icons).Descendants().Attributes(xaml + "Key")
            .Select(key => key.Value).ToHashSet(StringComparer.Ordinal);
        var missing = items.Where(item => !keys.Contains("Icon." + item.Icon)).Select(item => item.Id).ToArray();
        check(missing.Length == 0, "设置导航图标均存在：" + string.Join(", ", missing));

        // 样式守卫（settings-design-spec.md §10.3）：设置页视图与代码不出现内嵌样式、裸 hex 与内联字号。
        // 分类图标色集中在 SettingsNavPalette（§9 声明的唯一例外）。
        var app = Path.Combine(root?.FullName ?? throw new InvalidOperationException("找不到仓库根"), "src", "FuFuCode.App");
        var settingsDir = Path.Combine(app, "Views", "Settings");
        if (Directory.Exists(settingsDir))
        {
            foreach (var file in Directory.EnumerateFiles(settingsDir, "*.axaml", SearchOption.AllDirectories))
            {
                var text = File.ReadAllText(file);
                var name = Path.GetFileName(file);
                check(!text.Contains("<Style", StringComparison.Ordinal) && !text.Contains("UserControl.Styles", StringComparison.Ordinal),
                    "设置页视图不含内嵌样式：" + name);
                check(!Regex.IsMatch(text, "#[0-9A-Fa-f]{6}"), "设置页视图不写裸 hex：" + name);
                check(!text.Contains("FontSize=", StringComparison.Ordinal), "设置页视图不写内联字号：" + name);
            }
            foreach (var file in Directory.EnumerateFiles(settingsDir, "*.cs", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                check(!Regex.IsMatch(File.ReadAllText(file), "#[0-9A-Fa-f]{6}"), "设置页代码不写裸 hex：" + name);
            }
        }
        var settingsPageAxaml = Path.Combine(app, "Views", "SettingsPage.axaml");
        if (File.Exists(settingsPageAxaml))
        {
            var text = File.ReadAllText(settingsPageAxaml);
            check(!text.Contains("<Style", StringComparison.Ordinal) && !text.Contains("UserControl.Styles", StringComparison.Ordinal),
                "SettingsPage.axaml 不含内嵌样式");
            check(!Regex.IsMatch(text, "#[0-9A-Fa-f]{6}"), "SettingsPage.axaml 不写裸 hex");
        }
        var experienceDir = Path.Combine(app, "Features", "SettingsExperience");
        if (Directory.Exists(experienceDir))
            foreach (var file in Directory.EnumerateFiles(experienceDir, "*.cs", SearchOption.AllDirectories))
            {
                // 分类图标色板是规范 §9 声明的唯一裸 hex 例外。
                if (Path.GetFileName(file).Equals("SettingsNavPalette.cs", StringComparison.Ordinal)) continue;
                check(!Regex.IsMatch(File.ReadAllText(file), "#[0-9A-Fa-f]{6}"), "设置导航目录不写裸 hex：" + Path.GetFileName(file));
            }
    }
}
