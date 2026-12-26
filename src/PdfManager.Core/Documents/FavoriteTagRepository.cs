using Microsoft.Data.Sqlite;
using PdfManager.Core.Catalog;
using PdfManager.Core.Text;

namespace PdfManager.Core.Documents;

// お気に入り専用のタグ(決定ログ LA-4〜LA-9)。お気に入りの文書だけに付けられ、版の系列ではそろえる
public sealed class FavoriteTagRepository(SqliteConnection connection)
{
    // 文書 ID → 付いている専用タグの名前(名前の逆順、LA-8)
    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetAll()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT document_id, name FROM favorite_tags;";
        using var reader = command.ExecuteReader();
        var all = new Dictionary<string, List<string>>();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            (all.TryGetValue(id, out var names) ? names : all[id] = []).Add(reader.GetString(1));
        }
        return all.ToDictionary(p => p.Key, p => Order(p.Value));
    }

    // 決定ログ LA-8: 名前の逆順(202612 が 202611 より上)。数字は数として比べる
    public static IReadOnlyList<string> Order(IEnumerable<string> names) => names.OrderByDescending(n => n, NaturalOrder.Instance).ToList();

    // お気に入りの文書に付ける。同じ名前(全角・半角などの違いを含む)が既にあれば、その書き方にそろえる
    public void Add(IReadOnlyCollection<string> documentIds, string name)
    {
        var (cleaned, normalized) = Validate(name);
        using var transaction = connection.BeginTransaction();
        var existing = ExistingName(normalized, transaction) ?? cleaned;
        foreach (var id in documentIds)
        {
            Execute(transaction, $"""
                INSERT OR IGNORE INTO favorite_tags (document_id, name, normalized_name)
                SELECT id, $name, $normalized FROM documents WHERE is_favorite = 1 AND {SameSeries};
                """, ("$id", id), ("$name", existing), ("$normalized", normalized));
        }
        transaction.Commit();
    }

    public void Remove(IReadOnlyCollection<string> documentIds, string name)
    {
        using var transaction = connection.BeginTransaction();
        foreach (var id in documentIds)
        {
            Execute(transaction, $"DELETE FROM favorite_tags WHERE normalized_name = $normalized AND document_id IN (SELECT id FROM documents WHERE {SameSeries});",
                ("$id", id), ("$normalized", NameNormalizer.Normalize(name)));
        }
        transaction.Commit();
    }

    // 名前の変更。変えた先の名前が既にあれば、1 つにまとまる
    public void Rename(string name, string newName)
    {
        var from = NameNormalizer.Normalize(name);
        var (cleaned, to) = Validate(newName);
        using var transaction = connection.BeginTransaction();
        if (from != to)
        {
            cleaned = ExistingName(to, transaction) ?? cleaned;
            Execute(transaction, "UPDATE OR IGNORE favorite_tags SET name = $name, normalized_name = $to WHERE normalized_name = $from;",
                ("$name", cleaned), ("$to", to), ("$from", from));
            Execute(transaction, "DELETE FROM favorite_tags WHERE normalized_name = $from;", ("$from", from));
        }
        else
        {
            Execute(transaction, "UPDATE favorite_tags SET name = $name WHERE normalized_name = $from;", ("$name", cleaned), ("$from", from));
        }
        transaction.Commit();
    }

    public void Delete(string name) =>
        Execute(null, "DELETE FROM favorite_tags WHERE normalized_name = $normalized;", ("$normalized", NameNormalizer.Normalize(name)));

    // この専用タグが付いている文書(サブへの書き込みのため、旧版も含む)
    public IReadOnlyList<string> DocumentsWith(string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT document_id FROM favorite_tags WHERE normalized_name = $normalized;";
        command.Parameters.AddWithValue("$normalized", NameNormalizer.Normalize(name));
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0));
        }
        return ids;
    }

    internal const string SameSeries = "(id = $id OR (series_id IS NOT NULL AND series_id = (SELECT series_id FROM documents WHERE id = $id)))";

    private static (string Cleaned, string Normalized) Validate(string name)
    {
        var cleaned = NameNormalizer.Clean(name);
        return cleaned.Length == 0 ? throw new CatalogException("お気に入りタグの名前を入力してください。") : (cleaned, NameNormalizer.Normalize(cleaned));
    }

    private string? ExistingName(string normalized, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name FROM favorite_tags WHERE normalized_name = $normalized LIMIT 1;";
        command.Parameters.AddWithValue("$normalized", normalized);
        return command.ExecuteScalar() as string;
    }

    private void Execute(SqliteTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        command.ExecuteNonQuery();
    }
}
