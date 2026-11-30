using PdfManager.Core.Catalog;
using PdfManager.Core.Database;
using PdfManager.Core.Documents;
using PdfManager.Core.Export;
using PdfManager.Core.Library;
using PdfManager.Core.Search;

namespace PdfManager.Core.Tests;

// 決定ログ IA-1〜IA-9(メイン画面のタブ)・IB-1〜IB-5(タグ設定の書き出し・取り込み)
public sealed class MainTabTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 14, 10, 0, 0, TimeSpan.FromHours(9));

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"pdfmanager-test-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private LibraryInfo NewLibrary(string name) => LibraryService.Create(Directory.CreateDirectory(Path.Combine(_root, name)).FullName, name);

    private static void InsertDocument(Microsoft.Data.Sqlite.SqliteConnection connection, string id, params long[] tags) =>
        new DocumentRepository(connection).Insert(new NewDocument(id, id, "hash-" + id, id + ".pdf", 1, 1, id + ".pdf"), [], Now, null, tags.ToHashSet());

    [Fact]
    public void Tabs_AddRenameMoveDelete_AndConditionsFollowTags()
    {
        var library = NewLibrary("lib");
        using var connection = PdfManagerDatabase.Open(library.DataFolder.DatabasePath);
        var catalog = new CatalogRepository(connection);
        var area = catalog.AddGroup("エリア", 1);
        var ueno = catalog.AddTag("上野", area);
        var report = catalog.AddTag("報告書");
        var tabs = new MainTabRepository(connection);

        var shop = tabs.Add(" 店舗 ");
        var reports = tabs.Add("報告書");
        tabs.SetTags(shop, [ueno, ueno]);
        tabs.SetGroups(shop, [area]);
        tabs.SetTags(reports, [report]);

        Assert.Equal(["店舗", "報告書"], tabs.GetAll().Select(t => t.Name));
        Assert.Equal([ueno], tabs.GetAll()[0].TagIds);
        Assert.Equal([area], tabs.GetAll()[0].GroupIds);
        Assert.Throws<CatalogException>(() => tabs.Add("店舗"));
        Assert.Throws<CatalogException>(() => tabs.Add("すべて"));
        Assert.Throws<CatalogException>(() => tabs.Add(" "));

        tabs.Move(reports, -1);
        tabs.Rename(shop, "店舗関連");
        Assert.Equal(["報告書", "店舗関連"], tabs.GetAll().Select(t => t.Name));

        // 統合すると条件も統合先へ、タグ・グループを消すと条件から外れる
        var ueno2 = catalog.AddTag("うえの", area);
        catalog.MergeTags(ueno, ueno2);
        Assert.Equal([ueno2], tabs.GetAll()[1].TagIds);
        catalog.DeleteTag(ueno2);
        catalog.DeleteGroup(area);
        Assert.Empty(tabs.GetAll()[1].TagIds);
        Assert.Empty(tabs.GetAll()[1].GroupIds);

        tabs.Delete(reports);
        Assert.Equal(["店舗関連"], tabs.GetAll().Select(t => t.Name));
        for (var i = 0; i < MainTabRepository.MaxTabs - 1; i++)
        {
            tabs.Add($"タブ{i}");
        }
        Assert.Throws<CatalogException>(() => tabs.Add("21 個目"));
    }

    [Fact]
    public void Search_ScopeTagsLimitResults_UnderOtherConditions()
    {
        var library = NewLibrary("lib");
        using var connection = PdfManagerDatabase.Open(library.DataFolder.DatabasePath);
        var catalog = new CatalogRepository(connection);
        var whisky = catalog.AddTag("ウィスキー");
        var ramen = catalog.AddTag("ラーメン");
        var report = catalog.AddTag("報告書");
        InsertDocument(connection, "a1", whisky);
        InsertDocument(connection, "b2", ramen, report);
        InsertDocument(connection, "c3", report);
        InsertDocument(connection, "d4");
        var index = DocumentSearchIndex.Load(connection);

        // 飲食タブ = ウィスキー・ラーメンのどれか
        var food = new SearchQuery { ScopeTagIds = [whisky, ramen] };
        Assert.Equal(["a1", "b2"], index.Search(food).Select(e => e.Id).Order());
        // タブの中での絞り込みは重ねて効く
        Assert.Equal(["b2"], index.Search(food with { IncludedTagIds = [report] }).Select(e => e.Id));
        Assert.Empty(index.Search(food with { UntaggedOnly = true }));
        Assert.Equal(4, index.Search(new SearchQuery()).Count);
    }

    [Fact]
    public void TagSettings_ExportThenImport_AddsOnlyMissing_AndReportsDifferences()
    {
        var source = NewLibrary("source");
        TagSettingsFile file;
        using (var connection = PdfManagerDatabase.Open(source.DataFolder.DatabasePath))
        {
            var catalog = new CatalogRepository(connection);
            var area = catalog.AddGroup("エリア", 1);
            catalog.SetGroupPinned(area, true);
            var manager = catalog.AddGroup("マネージャー", 2);
            var ueno = catalog.AddTag("上野", area);
            var east = catalog.AddTag("東エリア", area);
            catalog.SetTagParentTag(ueno, east);
            var tanaka = catalog.AddTag("田中", manager, [ueno]);
            catalog.SetAliases(tanaka, ["たなか"]);
            catalog.AddTag("報告書");
            catalog.AddField("店舗コード", FieldType.Text);
            var tabs = new MainTabRepository(connection);
            var shop = tabs.Add("店舗");
            tabs.SetTags(shop, [ueno, east]);
            tabs.SetGroups(shop, [area]);
            file = TagSettings.Build(connection, source, Now);
        }
        // ファイルを経由する(書き出した JSON を読み直す)
        file = TagSettings.Deserialize(System.Text.Encoding.UTF8.GetString(TagSettings.Serialize(file)));
        Assert.Equal("タグ設定_source_2026-11-14.json", TagSettings.FileName(source, Now));

        var target = NewLibrary("target");
        using (var connection = PdfManagerDatabase.Open(target.DataFolder.DatabasePath))
        {
            var catalog = new CatalogRepository(connection);
            // 先にあるもの:順位の違うエリア、グループの違う報告書
            catalog.AddGroup("エリア", 3);
            var reports = catalog.AddGroup("書類", TagGroup.IndependentRank);
            catalog.AddTag("報告書", reports);

            var plan = TagSettings.Plan(connection, file, target);
            Assert.True(plan.IsOtherLibrary);
            Assert.Equal(1, plan.NewGroups);
            Assert.Equal(3, plan.NewTags);
            Assert.Equal(1, plan.NewFields);
            Assert.Equal(1, plan.NewTabs);
            Assert.Equal(1, plan.NewAliases);
            Assert.Equal(1, plan.NewParentTags);
            // エリアがこの PC では順位 3 のため、順位 2 の田中を上野に紐づけられない
            Assert.Equal(0, plan.NewLinks);
            Assert.Contains(plan.Differences, d => d.Contains("エリア") && d.Contains("順位"));
            Assert.Contains(plan.Differences, d => d.Contains("報告書") && d.Contains("グループ"));
            // 見積もりだけではデータベースは変わらない
            Assert.Single(catalog.GetTags());

            var result = TagSettings.Apply(connection, file, target);
            Assert.Empty(result.Skipped);
            var tags = catalog.GetTags().ToDictionary(t => t.Name);
            Assert.Equal("東エリア", tags["上野"].ParentTagName);
            Assert.Equal(["たなか"], tags["田中"].AliasNames);
            Assert.Equal("書類", tags["報告書"].GroupName);
            Assert.Equal(3, catalog.GetGroups().Single(g => g.Name == "エリア").Rank);
            var tab = new MainTabRepository(connection).GetAll().Single();
            Assert.Equal("店舗", tab.Name);
            Assert.Equal(2, tab.TagIds.Count);
            Assert.Single(tab.GroupIds);

            // もう一度取り込んでも足すものはない
            Assert.Equal(0, TagSettings.Plan(connection, file, target).NewTotal);
        }

        // 空のライブラリへは、紐づけも含めてそのまま入る
        var empty = NewLibrary("empty");
        using (var connection = PdfManagerDatabase.Open(empty.DataFolder.DatabasePath))
        {
            var result = TagSettings.Apply(connection, file, empty);
            Assert.Equal(1, result.Plan.NewLinks);
            var tags = new CatalogRepository(connection).GetTags().ToDictionary(t => t.Name);
            Assert.Equal(["上野"], tags["田中"].ParentNames);
            Assert.True(new CatalogRepository(connection).GetGroups().Single(g => g.Name == "エリア").IsPinned);
        }
    }

    // 決定ログ JA-1〜JA-3・JB-2〜JB-4: 最近開いた・お気に入り
    [Fact]
    public void RecentAndFavorites_FilterAndOrder()
    {
        var library = NewLibrary("lib");
        using var connection = PdfManagerDatabase.Open(library.DataFolder.DatabasePath);
        var documents = new DocumentRepository(connection);
        foreach (var id in new[] { "a1", "b2", "c3", "d4" })
        {
            InsertDocument(connection, id);
        }
        documents.RecordView("c3", Now);
        documents.RecordView("a1", Now.AddMinutes(1));
        documents.RecordView("b2", Now.AddMinutes(2));
        // 版の系列:d4 を基に e5 を新しい版にする前に d4 をお気に入りにしておくと、新しい版にも付く
        documents.SetFavorite(["d4", "c3"], true);
        InsertDocument(connection, "e5");
        new VersionRepository(connection).AddNewestVersion("d4", "e5");

        var index = DocumentSearchIndex.Load(connection);
        // 開いた順(新しい順)の上位 N 件
        Assert.Equal(["b2", "a1"], index.Search(new SearchQuery { RecentLimit = 2 }).Select(e => e.Id));
        Assert.Equal(["b2", "a1", "c3"], index.Search(new SearchQuery { RecentLimit = 10, Sort = SortKey.Title }).Select(e => e.Id));
        Assert.Equal(["c3"], index.RecentlyViewed(10).Where(e => e.IsFavorite).Select(e => e.Id));
        Assert.Equal(["b2", "a1", "c3"], index.RecentlyViewed(100).Select(e => e.Id));
        // お気に入りだけ(旧版の d4 は出さず、引き継いだ e5 を出す)
        Assert.Equal(["c3", "e5"], index.Search(new SearchQuery { FavoritesOnly = true }).Select(e => e.Id).Order());
        // 外すと系列ごと外れる
        documents.SetFavorite(["e5"], false);
        Assert.Equal(["c3"], DocumentSearchIndex.Load(connection).Search(new SearchQuery { FavoritesOnly = true }).Select(e => e.Id));
    }

    [Fact]
    public void TagSettings_RejectsOtherFiles()
    {
        Assert.Throws<LibraryException>(() => TagSettings.Deserialize("{\"hello\":1}"));
        Assert.Throws<LibraryException>(() => TagSettings.Deserialize("not json"));
        var ex = Assert.Throws<LibraryException>(() => TagSettings.Deserialize(
            "{\"format\":\"PdfManagerTagSettings\",\"version\":9,\"appVersion\":\"2027.1.1.0900\",\"libraryId\":\"x\",\"libraryName\":\"x\",\"exportedAt\":\"2026-11-14T00:00:00+09:00\"}"));
        Assert.Contains("2027.1.1.0900 以降", ex.Message);
    }
}
