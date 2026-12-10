using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using M30TestApp.Core.Common;

namespace M30TestApp.Core.Config;

/// <summary>
/// 方案目录的扁平索引。
///
/// 2026-12-10 起「方案」和「传感器型号」合并成一个概念：一个方案就是一个 ini 文件，
/// 新建的方案直接放在 <c>setting/TestConfig/&lt;方案名&gt;.ini</c>，不再套子文件夹。
/// 老的「文件夹/型号」两层结构继续兼容读取，但只有名字重名时才显示文件夹前缀。
/// </summary>
public sealed record PlanEntry(string Name, string Folder, string Path, string Display);

public static class PlanCatalog
{
    /// <summary>扫描所有可用方案（根目录 + 各子目录的 *.ini）。</summary>
    public static IReadOnlyList<PlanEntry> List()
    {
        if (!Directory.Exists(AppPaths.TestConfigDir))
            return Array.Empty<PlanEntry>();

        var raw = new List<(string Name, string Folder, string Path)>();

        foreach (var file in Directory.GetFiles(AppPaths.TestConfigDir, "*.ini", SearchOption.TopDirectoryOnly))
            raw.Add((Path.GetFileNameWithoutExtension(file), "", file));

        foreach (var dir in Directory.GetDirectories(AppPaths.TestConfigDir)
                     .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
            foreach (var file in Directory.GetFiles(dir, "*.ini", SearchOption.TopDirectoryOnly)
                         .OrderBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase))
                raw.Add((Path.GetFileNameWithoutExtension(file), Path.GetFileName(dir), file));

        // 名字全局唯一 → 下拉里只显示方案名；重名时才带文件夹前缀区分。
        var nameCount = raw.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                           .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        return raw
            .Select(x => new PlanEntry(
                x.Name, x.Folder, x.Path,
                nameCount[x.Name] > 1 && !string.IsNullOrWhiteSpace(x.Folder)
                    ? $"{x.Folder}/{x.Name}"
                    : x.Name))
            .OrderBy(e => e.Display, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>按当前方案的 Name + FolderName 找到匹配项（优先同文件夹，再按名字找）。</summary>
    public static PlanEntry? Find(TestPlan? plan)
    {
        if (plan is null) return null;
        var all = List();
        return all.FirstOrDefault(e => e.Name == plan.Name &&
                                      e.Folder == plan.FolderName)
               ?? all.FirstOrDefault(e => e.Name == plan.Name);
    }

    /// <summary>按显示名（下拉 SelectedItem）找到条目。</summary>
    public static PlanEntry? FindByDisplay(string? display, IEnumerable<PlanEntry> entries) =>
        string.IsNullOrWhiteSpace(display)
            ? null
            : entries.FirstOrDefault(e => e.Display == display);
}
