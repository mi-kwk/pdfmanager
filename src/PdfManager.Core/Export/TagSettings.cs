using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PdfManager.Core.Catalog;
using PdfManager.Core.Database;
using PdfManager.Core.Library;
using PdfManager.Core.Text;

namespace PdfManager.Core.Export;

// ==== タグ設定の書き出し・取り込み(決定ログ IB-1〜IB-5) ====
// タググループ・タグ(紐づけ・大分類・別名)・補助項目・メイン画面のタブを 1 つの JSON にする。PDF とタグの付け方は含めない

public sealed record TagSettingsFile(
    string Format,
    int Version,
    string? AppVersion,
    string LibraryId,
    string LibraryName,
    DateTimeOffset ExportedAt,
    IReadOnlyList<TagSettingsGroup> Groups,
    IReadOnlyList<TagSettingsTag> Tags,
    IReadOnlyList<TagSettingsField> Fields,
    IReadOnlyList<TagSettingsTab> Tabs);

public sealed record TagSettingsGroup(string Name, int Rank, bool IsPinned);

// Group は null なら自由タグ。Parents は紐づく 1 つ上の順位のタグ、ParentTag は同じグループの中の大分類
public sealed record TagSettingsTag(string Name, string? Group, IReadOnlyList<string> Parents, string? ParentTag, IReadOnlyList<string> Aliases);

public sealed record TagSettingsField(string Name, string Type);

public sealed record TagSettingsTab(string Name, IReadOnlyList<string> Tags, IReadOnlyList<string> Groups);

// 取り込む前の見積もり(IB-3)。Differences は今のままにする違い(利用者に知らせる)
public sealed record TagSettingsPlan(
    int NewGroups, int NewTags, int NewLinks, int NewParentTags, int NewAliases, int NewFields, int NewTabs,
    IReadOnlyList<string> Differences, bool IsOtherLibrary, string SourceLibraryName)
{
    public int NewTotal => NewGroups + NewTags + NewLinks + NewParentTags + NewAliases + NewFields + NewTabs;

    public string Summary => NewTotal == 0 ? "新しく足すものはありません"
        : string.Join("、", new[]
        {
            (NewGroups, "タググループ"), (NewTags, "タグ"), (NewLinks, "紐づけ"), (NewParentTags, "大分類"),
            (NewAliases, "別名"), (NewFields, "補助項目"), (NewTabs, "タブ"),
        }.Where(x => x.Item1 > 0).Select(x => $"{x.Item2} {x.Item1:N0} 件"));
}

public sealed record TagSettingsResult(TagSettingsPlan Plan, IReadOnlyList<string> Skipped);

public static class TagSettings
{
    public const string FormatName = "PdfManagerTagSettings";
    public const int FormatVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // 書き出すファイルの名前(決定ログ IB-2):タグ設定_ライブラリ名_日付.json
    public static string FileName(LibraryInfo library, DateTimeOffset now) =>
        $"タグ設定_{FileNames.Sanitize(library.Name, "library")}_{now:yyyy-MM-dd}.json";

    public static TagSettingsFile Build(SqliteConnection connection, LibraryInfo library, DateTimeOffset now)
    {
        var catalog = new CatalogRepository(connection);
        var groups = catalog.GetGroups();
        var groupNames = groups.ToDictionary(g => g.Id, g => g.Name);
        var tags = catalog.GetTags();
        var tagNames = tags.ToDictionary(t => t.Id, t => t.Name);
        return new TagSettingsFile(FormatName, FormatVersion, PdfManagerDatabase.AppVersion, library.Id.ToString("D"), library.Name, now,
            groups.Select(g => new TagSettingsGroup(g.Name, g.Rank, g.IsPinned)).ToList(),
            tags.Select(t => new TagSettingsTag(t.Name, t.GroupName, t.ParentNames, t.ParentTagName, t.AliasNames)).ToList(),
            catalog.GetFields().Where(f => f.Type != FieldType.Select).Select(f => new TagSettingsField(f.Name, FieldTypes.ToDb(f.Type))).ToList(),
            new MainTabRepository(connection).GetAll()
                .Select(t => new TagSettingsTab(t.Name,
                    t.TagIds.Where(tagNames.ContainsKey).Select(id => tagNames[id]).ToList(),
                    t.GroupIds.Where(groupNames.ContainsKey).Select(id => groupNames[id]).ToList()))
                .ToList());
    }

    public static byte[] Serialize(TagSettingsFile file) => JsonSerializer.SerializeToUtf8Bytes(file, JsonOptions);

    public static TagSettingsFile Deserialize(string json)
    {
        TagSettingsFile? file;
        try
        {
            file = JsonSerializer.Deserialize<TagSettingsFile>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new LibraryException($"タグ設定のファイルを読めませんでした。({ex.Message})");
        }
        if (file is null || file.Format != FormatName)
        {
            throw new LibraryException("PdfManager のタグ設定のファイルではありません。「タグ設定_〇〇.json」を選んでください。");
        }
        if (file.Version > FormatVersion)
        {
            throw new LibraryException(file.AppVersion is { } version
                ? $"バージョン {version} の PdfManager で書き出したタグ設定です。PdfManager.exe をバージョン {version} 以降に更新してから取り込んでください。"
                : "新しいバージョンの PdfManager で書き出したタグ設定です。PdfManager.exe を更新してから取り込んでください。");
        }
        return file with
        {
            Groups = file.Groups ?? [],
            Tags = file.Tags ?? [],
            Fields = file.Fields ?? [],
            Tabs = file.Tabs ?? [],
        };
    }

    // 決定ログ IB-3: 取り込む前の見積もり(データベースは変えない)
    public static TagSettingsPlan Plan(SqliteConnection connection, TagSettingsFile file, LibraryInfo library) =>
        Run(connection, file, library, apply: false).Plan;

    // 決定ログ IB-3: 名前で突き合わせ、ないものだけを足す。消す・名前を変える・グループを移すことはしない
    public static TagSettingsResult Apply(SqliteConnection connection, TagSettingsFile file, LibraryInfo library) =>
        Run(connection, file, library, apply: true);

    private static string Key(string name) => NameNormalizer.Normalize(name);

    private static TagSettingsResult Run(SqliteConnection connection, TagSettingsFile file, LibraryInfo library, bool apply)
    {
        var catalog = new CatalogRepository(connection);
        var tabsRepository = new MainTabRepository(connection);
        var differences = new List<string>();
        var skipped = new List<string>();

        // ---- タググループ ----
        var groups = catalog.GetGroups().ToDictionary(g => Key(g.Name));
        // 取り込んだあとの順位(新しく作るものはファイルの順位)
        var rankByGroup = groups.ToDictionary(g => g.Key, g => g.Value.Rank);
        var newGroups = new List<TagSettingsGroup>();
        foreach (var group in file.Groups.DistinctBy(g => Key(g.Name)))
        {
            if (groups.TryGetValue(Key(group.Name), out var existing))
            {
                if (existing.Rank != group.Rank)
                {
                    differences.Add($"タググループ「{existing.Name}」の順位:この PC は{TagRanks.Label(existing.Rank)}、ファイルは{TagRanks.Label(group.Rank)}(今のまま)");
                }
                continue;
            }
            newGroups.Add(group);
            rankByGroup[Key(group.Name)] = group.Rank;
        }

        // ---- 補助項目 ----
        var fields = catalog.GetFields().ToDictionary(f => Key(f.Name));
        var newFields = new List<TagSettingsField>();
        foreach (var field in file.Fields.DistinctBy(f => Key(f.Name)))
        {
            FieldType type;
            try
            {
                type = FieldTypes.FromDb(field.Type);
            }
            catch (ArgumentOutOfRangeException)
            {
                skipped.Add($"補助項目「{field.Name}」:型がわかりません({field.Type})");
                continue;
            }
            if (fields.TryGetValue(Key(field.Name), out var existing))
            {
                if (existing.Type != type)
                {
                    differences.Add($"補助項目「{existing.Name}」の型:この PC は{FieldTypes.DisplayName(existing.Type)}、ファイルは{FieldTypes.DisplayName(type)}(今のまま)");
                }
                continue;
            }
            if (type != FieldType.Select)
            {
                newFields.Add(field);
            }
        }

        // ---- タグ ----
        var tags = catalog.GetTags();
        var tagByKey = tags.ToDictionary(t => Key(t.Name));
        var aliasOwner = tags.SelectMany(t => t.AliasNames.Select(a => (Key: Key(a), Tag: t))).DistinctBy(x => x.Key).ToDictionary(x => x.Key, x => x.Tag);
        TagSummary? FindTag(string name) => tagByKey.GetValueOrDefault(Key(name)) ?? aliasOwner.GetValueOrDefault(Key(name));
        var fileTags = file.Tags.DistinctBy(t => Key(t.Name)).ToList();
        // 取り込んだあとのグループ(既存のタグは今のグループ、新しいタグはファイルのグループ)
        var groupOfTag = new Dictionary<string, string?>();
        var newTags = new List<TagSettingsTag>();
        foreach (var tag in fileTags)
        {
            if (FindTag(tag.Name) is { } existing)
            {
                groupOfTag[Key(existing.Name)] = existing.GroupName is null ? null : Key(existing.GroupName);
                groupOfTag.TryAdd(Key(tag.Name), groupOfTag[Key(existing.Name)]);
                if (Key(existing.GroupName ?? "") != Key(tag.Group ?? ""))
                {
                    differences.Add($"タグ「{existing.Name}」のグループ:この PC は「{existing.GroupLabel}」、ファイルは「{tag.Group ?? "自由タグ"}」(今のまま)");
                }
                continue;
            }
            newTags.Add(tag);
            groupOfTag[Key(tag.Name)] = tag.Group is null ? null : Key(tag.Group);
        }
        int? RankOf(string tagName) => groupOfTag.TryGetValue(Key(tagName), out var group) && group is not null && rankByGroup.TryGetValue(group, out var rank) ? rank : null;
        bool Exists(string tagName) => groupOfTag.ContainsKey(Key(tagName)) || FindTag(tagName) is not null;
        string CanonicalName(string tagName) => FindTag(tagName)?.Name ?? tagName;

        // 紐づけ(1 つ上の順位のタグだけ)
        var linksToAdd = new List<(string Child, string Parent)>();
        foreach (var tag in fileTags)
        {
            var existing = FindTag(tag.Name);
            var current = existing?.ParentNames.Select(Key).ToHashSet() ?? [];
            foreach (var parent in tag.Parents.Where(p => Exists(p)))
            {
                var parentName = CanonicalName(parent);
                if (current.Contains(Key(parentName)) || RankOf(tag.Name) is not { } rank || rank < 2 || RankOf(parentName) != rank - 1)
                {
                    continue;
                }
                linksToAdd.Add((existing?.Name ?? tag.Name, parentName));
            }
        }

        // 大分類(同じグループの中だけ。今の大分類があれば今のまま)
        var parentTagsToSet = new List<(string Child, string Parent)>();
        foreach (var tag in fileTags.Where(t => t.ParentTag is not null && Exists(t.ParentTag)))
        {
            var existing = FindTag(tag.Name);
            var parentName = CanonicalName(tag.ParentTag!);
            if (existing?.ParentTagName is { } currentParent)
            {
                if (Key(currentParent) != Key(parentName))
                {
                    differences.Add($"タグ「{existing.Name}」の大分類:この PC は「{currentParent}」、ファイルは「{parentName}」(今のまま)");
                }
                continue;
            }
            if (groupOfTag.GetValueOrDefault(Key(tag.Name)) == groupOfTag.GetValueOrDefault(Key(parentName)) && Key(parentName) != Key(tag.Name))
            {
                parentTagsToSet.Add((existing?.Name ?? tag.Name, parentName));
            }
        }

        // 別名(どのタグの名前・別名とも重ならないものだけ)
        var usedNames = tagByKey.Keys.Concat(aliasOwner.Keys).Concat(newTags.Select(t => Key(t.Name))).ToHashSet();
        var aliasesToAdd = new List<(string Tag, string Alias)>();
        foreach (var tag in fileTags)
        {
            foreach (var alias in tag.Aliases.Where(a => NameNormalizer.Clean(a).Length > 0))
            {
                if (usedNames.Add(Key(alias)))
                {
                    aliasesToAdd.Add((FindTag(tag.Name)?.Name ?? tag.Name, NameNormalizer.Clean(alias)));
                }
            }
        }

        // ---- タブ ----
        var existingTabs = tabsRepository.GetAll().ToDictionary(t => Key(t.Name));
        var tagNamesById = tags.ToDictionary(t => t.Id, t => Key(t.Name));
        var groupNamesById = groups.Values.ToDictionary(g => g.Id, g => Key(g.Name));
        var newTabs = new List<TagSettingsTab>();
        foreach (var tab in file.Tabs.DistinctBy(t => Key(t.Name)))
        {
            if (Key(tab.Name) == Key(MainTabRepository.AllTabName))
            {
                continue;
            }
            if (existingTabs.TryGetValue(Key(tab.Name), out var existing))
            {
                var mine = existing.TagIds.Where(tagNamesById.ContainsKey).Select(id => tagNamesById[id]).ToHashSet();
                if (!mine.SetEquals(tab.Tags.Select(n => Key(CanonicalName(n)))))
                {
                    differences.Add($"タブ「{existing.Name}」の条件のタグが違います(今のまま)");
                }
                continue;
            }
            newTabs.Add(tab);
        }

        var plan = new TagSettingsPlan(newGroups.Count, newTags.Count, linksToAdd.Count, parentTagsToSet.Count, aliasesToAdd.Count, newFields.Count, newTabs.Count,
            differences, !string.Equals(file.LibraryId, library.Id.ToString("D"), StringComparison.OrdinalIgnoreCase), file.LibraryName);
        if (!apply)
        {
            return new TagSettingsResult(plan, skipped);
        }

        // ---- 足す ----
        void Try(string what, Action action)
        {
            try
            {
                action();
            }
            catch (CatalogException ex)
            {
                skipped.Add($"{what}:{ex.Message}");
            }
        }
        foreach (var group in newGroups)
        {
            Try($"タググループ「{group.Name}」", () =>
            {
                var id = catalog.AddGroup(group.Name, group.Rank);
                if (group.IsPinned)
                {
                    catalog.SetGroupPinned(id, true);
                }
            });
        }
        foreach (var field in newFields)
        {
            Try($"補助項目「{field.Name}」", () => catalog.AddField(field.Name, FieldTypes.FromDb(field.Type)));
        }
        var groupIds = catalog.GetGroups().ToDictionary(g => Key(g.Name), g => g.Id);
        foreach (var tag in newTags)
        {
            Try($"タグ「{tag.Name}」", () => catalog.AddTag(tag.Name, tag.Group is not null && groupIds.TryGetValue(Key(tag.Group), out var gid) ? gid : null));
        }
        Dictionary<string, TagSummary> Current() => catalog.GetTags().ToDictionary(t => Key(t.Name));
        var now = Current();
        foreach (var child in linksToAdd.GroupBy(l => Key(l.Child)))
        {
            if (!now.TryGetValue(child.Key, out var tag))
            {
                continue;
            }
            var parents = child.Select(l => now.GetValueOrDefault(Key(l.Parent))?.Id).OfType<long>();
            Try($"タグ「{tag.Name}」の紐づけ", () => catalog.SetTagParents(tag.Id, tag.ParentIds.Concat(parents), ignoreInvalid: true));
        }
        now = Current();
        foreach (var (child, parent) in parentTagsToSet)
        {
            if (now.TryGetValue(Key(child), out var tag) && now.TryGetValue(Key(parent), out var parentTag))
            {
                Try($"タグ「{tag.Name}」の大分類", () => catalog.SetTagParentTag(tag.Id, parentTag.Id));
            }
        }
        now = Current();
        foreach (var group in aliasesToAdd.GroupBy(a => Key(a.Tag)))
        {
            if (now.TryGetValue(group.Key, out var tag))
            {
                Try($"タグ「{tag.Name}」の別名", () => catalog.SetAliases(tag.Id, tag.AliasNames.Concat(group.Select(a => a.Alias))));
            }
        }
        now = Current();
        groupIds = catalog.GetGroups().ToDictionary(g => Key(g.Name), g => g.Id);
        foreach (var tab in newTabs)
        {
            Try($"タブ「{tab.Name}」", () =>
            {
                var id = tabsRepository.Add(tab.Name);
                tabsRepository.SetTags(id, tab.Tags.Select(n => now.GetValueOrDefault(Key(CanonicalName(n)))?.Id).OfType<long>());
                tabsRepository.SetGroups(id, tab.Groups.Select(n => groupIds.TryGetValue(Key(n), out var gid) ? gid : (long?)null).OfType<long>());
            });
        }
        return new TagSettingsResult(plan, skipped);
    }
}
