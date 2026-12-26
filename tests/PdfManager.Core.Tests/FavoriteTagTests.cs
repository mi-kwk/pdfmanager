using Microsoft.Data.Sqlite;
using PdfManager.Core.Catalog;
using PdfManager.Core.Database;
using PdfManager.Core.Documents;
using PdfManager.Core.Library;

namespace PdfManager.Core.Tests;

// 決定ログ LA-4〜LA-10(お気に入り専用のタグ)
public sealed class FavoriteTagTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"pdfmanager-test-{Guid.NewGuid():N}")).FullName;
    private readonly LibraryInfo _library;

    public FavoriteTagTests()
    {
        _library = LibraryService.Create(Folder("PC1"), "PDF管理");
        foreach (var id in new[] { "p1", "p2", "p3", "p4" })
        {
            var pdf = _library.DataFolder.GetPdfPath(id);
            Directory.CreateDirectory(Path.GetDirectoryName(pdf)!);
            File.WriteAllText(pdf, "%PDF-1.4 " + id);
            using var connection = Open(_library);
            new DocumentRepository(connection).Insert(new NewDocument(id, id, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(pdf))), id + ".pdf", new FileInfo(pdf).Length, 1, id + ".pdf"), [], DateTimeOffset.UtcNow);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static SqliteConnection Open(LibraryInfo library) => PdfManagerDatabase.Open(library.DataFolder.DatabasePath);

    private static string Tags(SqliteConnection connection, string id) =>
        string.Join(",", new FavoriteTagRepository(connection).GetAll().GetValueOrDefault(id) ?? []);

    [Fact]
    public void AddRemove_OnlyForFavorites_AndUnfavoriteClearsTags()
    {
        using var connection = Open(_library);
        var documents = new DocumentRepository(connection);
        var tags = new FavoriteTagRepository(connection);
        documents.SetFavorite(["p1", "p2", "p3"], true);

        tags.Add(["p1", "p2"], " 202612ラーメン ");
        tags.Add(["p3"], "202611ラーメン");
        // 書き方の違い(全角・半角)は同じタグとして扱い、先の書き方にそろえる
        tags.Add(["p1", "p3"], "２０２６１２ラーメン");
        // お気に入りでない PDF には付かない
        tags.Add(["p4"], "202612ラーメン");
        Assert.Equal("202612ラーメン", Tags(connection, "p1"));
        // 名前の逆順(新しい年月が上)
        Assert.Equal("202612ラーメン,202611ラーメン", Tags(connection, "p3"));
        Assert.Equal("", Tags(connection, "p4"));
        Assert.Throws<CatalogException>(() => tags.Add(["p1"], " "));
        // ふつうのタグには出ない
        Assert.Empty(new CatalogRepository(connection).GetTags());

        tags.Remove(["p3"], "202612ラーメン");
        Assert.Equal("202611ラーメン", Tags(connection, "p3"));

        // 外すとタグも消え、付け直しても戻らない
        documents.SetFavorite(["p1"], false);
        documents.SetFavorite(["p1"], true);
        Assert.Equal("", Tags(connection, "p1"));
        Assert.Equal("202612ラーメン", Tags(connection, "p2"));
    }

    [Fact]
    public void RenameMergesAndDeleteRemovesFromAll()
    {
        using var connection = Open(_library);
        new DocumentRepository(connection).SetFavorite(["p1", "p2", "p3"], true);
        var tags = new FavoriteTagRepository(connection);
        tags.Add(["p1", "p2"], "らーめん");
        tags.Add(["p2", "p3"], "ラーメン屋");

        tags.Rename("らーめん", "ラーメン屋");
        Assert.All(["p1", "p2", "p3"], id => Assert.Equal("ラーメン屋", Tags(connection, id)));
        tags.Rename("ラーメン屋", "Ramen");
        tags.Rename("Ramen", "RAMEN");
        Assert.Equal("RAMEN", Tags(connection, "p2"));
        Assert.Equal(["p1", "p2", "p3"], tags.DocumentsWith("ramen").Order());
        tags.Delete("RAMEN");
        Assert.Empty(tags.GetAll());
    }

    [Fact]
    public void Versions_ShareFavoriteTags()
    {
        using var connection = Open(_library);
        var documents = new DocumentRepository(connection);
        var tags = new FavoriteTagRepository(connection);
        var versions = new VersionRepository(connection);
        documents.SetFavorite(["p1"], true);
        tags.Add(["p1"], "A");

        // 新しい版に引き継ぐ。版のどれに付けても系列でそろう
        versions.AddNewestVersion("p1", "p2");
        Assert.Equal("A", Tags(connection, "p2"));
        tags.Add(["p2"], "B");
        Assert.Equal("B,A", Tags(connection, "p1"));
        tags.Remove(["p1"], "A");
        Assert.Equal("B", Tags(connection, "p2"));

        // 別々の PDF を版としてまとめたときも、最新版で見えなくならない
        versions.Group(["p1", "p3"]);
        Assert.Equal("B", Tags(connection, "p3"));
        documents.SetFavorite(["p3"], false);
        Assert.Empty(tags.GetAll());
    }

    [Fact]
    public void SubLibrary_CarriesFavoriteTags_BothWays()
    {
        using (var connection = Open(_library))
        {
            new DocumentRepository(connection).SetFavorite(["p1"], true);
            new FavoriteTagRepository(connection).Add(["p1"], "202612ラーメン");
        }
        var storage = new LibraryStorage(_library, () => [], "PC1");
        var sub = storage.CreateSub(Folder("HDD"), "過去");
        var subId = sub.Id.ToString("D");
        Assert.Empty(storage.Move(storage.PlanMove(["p1"], subId)).Problems);
        using (var connection = Open(sub))
        {
            Assert.Equal("202612ラーメン", Tags(connection, "p1"));
            // ほかの PC でタグを変えたのと同じ状態にする
            new FavoriteTagRepository(connection).Rename("202612ラーメン", "202701ラーメン");
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE library_meta SET value = 'other' WHERE key = 'sync_token';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        storage.Refresh();
        using (var connection = Open(_library))
        {
            Assert.Equal("202701ラーメン", Tags(connection, "p1"));
        }

        var change = storage.BeginChange(["p1"]);
        using (var connection = Open(_library))
        {
            new DocumentRepository(connection).SetFavorite(["p1"], false);
        }
        Assert.Empty(storage.CompleteChange(change));
        using (var connection = Open(sub))
        {
            Assert.Equal("", Tags(connection, "p1"));
        }
    }
}
