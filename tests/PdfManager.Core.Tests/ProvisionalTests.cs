using System.Security.Cryptography;
using PdfManager.Core.Database;
using PdfManager.Core.Documents;
using PdfManager.Core.Export;
using PdfManager.Core.Library;
using PdfManager.Core.Search;

namespace PdfManager.Core.Tests;

// 決定ログ KA-1〜KA-9(仮登録)
public sealed class ProvisionalTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"pdfmanager-test-{Guid.NewGuid():N}")).FullName;
    private readonly LibraryInfo _library;

    public ProvisionalTests() => _library = LibraryService.Create(Folder("PC1"), "PDF管理");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static void Add(LibraryInfo library, string id, bool provisional)
    {
        var pdf = library.DataFolder.GetPdfPath(id);
        Directory.CreateDirectory(Path.GetDirectoryName(pdf)!);
        File.WriteAllText(pdf, "%PDF-1.4 " + id);
        using var connection = PdfManagerDatabase.Open(library.DataFolder.DatabasePath);
        new DocumentRepository(connection).Insert(
            new NewDocument(id, id, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(pdf))), id + ".pdf", new FileInfo(pdf).Length, 1, id + ".pdf", IsProvisional: provisional),
            [], DateTimeOffset.UtcNow.AddDays(-1));
    }

    private static List<string> Provisional(LibraryInfo library)
    {
        using var connection = PdfManagerDatabase.Open(library.DataFolder.DatabasePath);
        return DocumentSearchIndex.Load(connection).Search(new SearchQuery { ProvisionalOnly = true, IncludeOldVersions = true }).Select(e => e.Id).Order().ToList();
    }

    [Fact]
    public void Provisional_IsListedAndSearchable_UntilMadeFormal()
    {
        Add(_library, "a1", provisional: true);
        Add(_library, "b2", provisional: false);
        Add(_library, "c3", provisional: true);

        Assert.Equal(["a1", "c3"], Provisional(_library));
        using var connection = PdfManagerDatabase.Open(_library.DataFolder.DatabasePath);
        // ふつうの一覧にも出る
        Assert.Equal(3, DocumentSearchIndex.Load(connection).Search(new SearchQuery()).Count);
        var repository = new DocumentRepository(connection);
        Assert.Equal([true, false], repository.GetDetails(["a1", "b2"]).Select(d => d.IsProvisional));

        // 名前などの保存だけでは仮登録のまま
        var detail = repository.GetDetails(["a1"])[0];
        repository.Update(new DocumentUpdate("a1", "直した名前", "", 0, detail.FileName, detail.FileNameSource, null, "", detail.FieldValues, detail.TagIds), DateTimeOffset.UtcNow);
        Assert.Equal(["a1", "c3"], Provisional(_library));

        // 正式登録(すでに正式登録のものが混ざっていてもよく、その更新日は変えない)
        var updated = Scalar(connection, "SELECT updated_at FROM documents WHERE id = 'b2';");
        repository.MakeFormal(["a1", "b2"], DateTimeOffset.UtcNow);
        Assert.Equal(["c3"], Provisional(_library));
        Assert.Equal("直した名前", repository.GetDetails(["a1"])[0].Title);
        Assert.Equal(updated, Scalar(connection, "SELECT updated_at FROM documents WHERE id = 'b2';"));
    }

    [Fact]
    public async Task Handoff_KeepsProvisional_AndOldFilesAreFormal()
    {
        Add(_library, "a1", provisional: true);
        Add(_library, "b2", provisional: false);
        var receiver = LibraryService.Create(Folder("PC2"), "PDF管理");
        var exported = ExportService.Run(new LibraryStorage(_library, () => [], "PC1"), ["a1", "b2"], Folder("USB"),
            new ExportOptions(WriteList: false, Handoff: true), DateTimeOffset.Now);
        var storage = new LibraryStorage(receiver, () => [], "PC2");
        using (var package = HandoffPackage.Open(exported.OutputPath))
        {
            await HandoffImporter.ImportAsync(storage, package, HandoffImporter.Plan(storage, package), new Dictionary<string, HandoffChoice>(), DateTimeOffset.Now);
        }
        Assert.Equal(["a1"], Provisional(receiver));

        // 仮登録の印がない(前のバージョンの)受け渡しは、正式登録として読む
        var path = Path.Combine(exported.OutputPath, HandoffFormat.ManifestFileName);
        var old = string.Join("\n", File.ReadAllLines(path).Where(l => !l.Contains("isProvisional"))).Replace("],\n    }", "]\n    }").Replace("],\n  }", "]\n  }");
        old = System.Text.RegularExpressions.Regex.Replace(old, @",(\s*[}\]])", "$1");
        Assert.All(HandoffFormat.Deserialize(old).Documents, d => Assert.False(d.IsProvisional));
    }

    [Fact]
    public void SubLibrary_CarriesProvisional_BothWays()
    {
        Add(_library, "a1", provisional: true);
        var storage = new LibraryStorage(_library, () => [], "PC1");
        var sub = storage.CreateSub(Folder("HDD"), "過去");
        storage.Move(storage.PlanMove(["a1"], sub.Id.ToString("D")));
        Assert.Equal(["a1"], Provisional(sub));

        var change = storage.BeginChange(["a1"]);
        using (var connection = PdfManagerDatabase.Open(_library.DataFolder.DatabasePath))
        {
            new DocumentRepository(connection).MakeFormal(["a1"], DateTimeOffset.UtcNow);
        }
        Assert.Empty(storage.CompleteChange(change));
        Assert.Empty(Provisional(sub));
        Assert.Empty(Provisional(_library));
    }

    [Fact]
    public void SavedSearch_KeepsProvisionalOnly()
    {
        using var connection = PdfManagerDatabase.Open(_library.DataFolder.DatabasePath);
        var repository = new SavedSearchRepository(connection);
        repository.Add("仮登録", new SavedSearchCondition { ProvisionalOnly = true });
        Assert.True(repository.GetAll().Single().Condition.ProvisionalOnly);
    }

    private static string Scalar(Microsoft.Data.Sqlite.SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (string)command.ExecuteScalar()!;
    }
}