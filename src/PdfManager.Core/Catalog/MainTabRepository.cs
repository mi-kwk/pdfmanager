using Microsoft.Data.Sqlite;
using PdfManager.Core.Text;

namespace PdfManager.Core.Catalog;

// メイン画面のタブ 1 つ(決定ログ IA-1〜IA-4)。TagIds はタブの条件(どれかのタグが付いている PDF)、
// GroupIds は左に出す項目(タググループ。空ならすべて)
public sealed record MainTab(long Id, string Name, int SortOrder, IReadOnlyList<long> TagIds, IReadOnlyList<long> GroupIds);

// メイン画面のタブ(決定ログ IA-7〜IA-9)。ライブラリ(データベース)に保存し、どの PC でも同じタブにする
public sealed class MainTabRepository(SqliteConnection connection)
{
    // 決定ログ IA-9:「すべて」を除いて 20 個まで
    public const int MaxTabs = 20;

    public IReadOnlyList<MainTab> GetAll()
    {
        var tags = Pairs("SELECT tab_id, tag_id FROM main_tab_tags ORDER BY tag_id;");
        var groups = Pairs("SELECT tab_id, group_id FROM main_tab_groups ORDER BY group_id;");
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, sort_order FROM main_tabs ORDER BY sort_order, id;";
        using var reader = command.ExecuteReader();
        var tabs = new List<MainTab>();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            tabs.Add(new MainTab(id, reader.GetString(1), reader.GetInt32(2),
                tags.Where(p => p.TabId == id).Select(p => p.Value).ToList(),
                groups.Where(p => p.TabId == id).Select(p => p.Value).ToList()));
        }
        return tabs;
    }

    public long Add(string name)
    {
        var cleaned = Validate(name, exceptId: null);
        if (Count() >= MaxTabs)
        {
            throw new CatalogException($"タブは {MaxTabs} 個まで作れます(「すべて」を除く)。");
        }
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO main_tabs (name, normalized_name, sort_order)
            VALUES ($name, $normalized, (SELECT COALESCE(MAX(sort_order), 0) + 1 FROM main_tabs)) RETURNING id;
            """;
        command.Parameters.AddWithValue("$name", cleaned);
        command.Parameters.AddWithValue("$normalized", NameNormalizer.Normalize(cleaned));
        return (long)command.ExecuteScalar()!;
    }

    public void Rename(long id, string name)
    {
        var cleaned = Validate(name, exceptId: id);
        Execute("UPDATE main_tabs SET name = $name, normalized_name = $normalized WHERE id = $id;",
            ("$name", cleaned), ("$normalized", NameNormalizer.Normalize(cleaned)), ("$id", id));
    }

    public void Delete(long id) => Execute("DELETE FROM main_tabs WHERE id = $id;", ("$id", id));

    // 並びを 1 つ前(-1)・後ろ(+1)へ
    public void Move(long id, int offset)
    {
        var tabs = GetAll().ToList();
        var index = tabs.FindIndex(t => t.Id == id);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= tabs.Count)
        {
            return;
        }
        (tabs[index], tabs[target]) = (tabs[target], tabs[index]);
        using var transaction = connection.BeginTransaction();
        for (var i = 0; i < tabs.Count; i++)
        {
            Execute("UPDATE main_tabs SET sort_order = $order WHERE id = $id;", transaction, ("$order", i + 1), ("$id", tabs[i].Id));
        }
        transaction.Commit();
    }

    // 決定ログ IA-2: タブの条件(どれかのタグ)
    public void SetTags(long id, IEnumerable<long> tagIds) => ReplacePairs("main_tab_tags", "tag_id", id, tagIds);

    // 決定ログ IA-4: 左に出す項目(空ならすべて)
    public void SetGroups(long id, IEnumerable<long> groupIds) => ReplacePairs("main_tab_groups", "group_id", id, groupIds);

    // 決定ログ IB-3: タグ設定の取り込みで、同じ名前のタブを探す
    public long? FindByName(string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM main_tabs WHERE normalized_name = $normalized;";
        command.Parameters.AddWithValue("$normalized", NameNormalizer.Normalize(name));
        return command.ExecuteScalar() as long?;
    }

    private long Count()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM main_tabs;";
        return (long)command.ExecuteScalar()!;
    }

    private string Validate(string name, long? exceptId)
    {
        var cleaned = NameNormalizer.Clean(name);
        if (cleaned.Length == 0)
        {
            throw new CatalogException("タブの名前を入力してください。");
        }
        if (NameNormalizer.Normalize(cleaned) == NameNormalizer.Normalize(AllTabName))
        {
            throw new CatalogException($"「{AllTabName}」は最初からあるタブの名前のため使えません。");
        }
        if (FindByName(cleaned) is { } existing && existing != exceptId)
        {
            throw new CatalogException("同じ名前のタブがすでにあります。");
        }
        return cleaned;
    }

    // 決定ログ IA-3: いちばん左の、条件のないタブ
    public const string AllTabName = "すべて";

    private void ReplacePairs(string table, string column, long tabId, IEnumerable<long> values)
    {
        using var transaction = connection.BeginTransaction();
        Execute($"DELETE FROM {table} WHERE tab_id = $id;", transaction, ("$id", tabId));
        foreach (var value in values.Distinct())
        {
            Execute($"INSERT OR IGNORE INTO {table} (tab_id, {column}) VALUES ($id, $value);", transaction, ("$id", tabId), ("$value", value));
        }
        transaction.Commit();
    }

    private List<(long TabId, long Value)> Pairs(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var list = new List<(long, long)>();
        while (reader.Read())
        {
            list.Add((reader.GetInt64(0), reader.GetInt64(1)));
        }
        return list;
    }

    private void Execute(string sql, params (string Name, object Value)[] parameters) => Execute(sql, null, parameters);

    private void Execute(string sql, SqliteTransaction? transaction, params (string Name, object Value)[] parameters)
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
