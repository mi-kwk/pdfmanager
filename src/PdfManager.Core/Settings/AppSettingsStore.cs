using System.Text.Encodings.Web;
using System.Text.Json;

namespace PdfManager.Core.Settings;

// Id はライブラリファイルの ID。フォルダごと移動されても同じライブラリだと判断できる(決定ログ R-1)
public sealed record RecentLibrary(string Name, string LibraryFilePath, Guid? Id = null);

// 一覧の並び替えと表示の種類(決定ログ L-5、L-9)。項目での並び替えはライブラリごとの項目 ID なので、見つからなければ登録日に戻す
public sealed record ViewPreferences(string Sort = "Registered", long? SortFieldId = null, bool Descending = true, bool ListView = false)
{
    public static ViewPreferences Default { get; } = new();
}

// ShowRegisterAll: 取り込み画面に「すべて登録」ボタンも表示する(決定ログ R-5、U-17②。初めはオフ)
// TagCollapseRank: タグの欄で、タグを選ぶと畳む順位の上限。0 は畳まない(決定ログ AA-1。初めは順位 1 だけ)
// UseTextTitleCandidates: 取り込み画面のタイトルの候補に、PDF の文字から作ったものも出す(決定ログ DF-3。初めはオン)
// DuplicateLooseMatch: 1 ページ目の重複チェックで「似ている」ものも出す(決定ログ DH-2。初めは「ほぼ同じ」だけ)
// RecordUsage: 分析画面のために、検索・閲覧の記録を残す(決定ログ DA-5。初めはオン)
// ArchiveAlertPercent: メインのドライブの空きがこの % を切ったら起動時に知らせる(決定ログ EA-6。0 は知らせない)
// LastHandoffs: ライブラリ ID ごとの、この PC で前回「受け渡し」を書き出した日時(決定ログ EB-8)
// LastRunVersion: この PC で前回起動した PdfManager のバージョン(決定ログ HA-6。上がっていたら「更新しました」と知らせる)
// ChildTagsCollapsed: 項目・タグ管理の「配下のタグ」の欄を畳んでいるか(決定ログ HC-7。初めは開いている)
// LastMainTabs: ライブラリ ID ごとの、前回開いていたメイン画面のタブ(決定ログ IA-5。0 は「すべて」)
// ShowBuiltInTabs: メイン画面に固定の「最近開いた」「お気に入り」タブを出すか(決定ログ JB-6。初めは出す)
// RecentTabCount:「最近開いた」タブに出す件数(決定ログ JA-3。10 か 30、初めは 10)
public sealed record AppSettings(string? LastLibraryFilePath, IReadOnlyList<RecentLibrary> RecentLibraries, ViewPreferences? View = null,
    bool ShowRegisterAll = false, int TagCollapseRank = AppSettings.DefaultTagCollapseRank, BackupPreferences? Backup = null,
    string? ExportFolder = null, bool UseTextTitleCandidates = true, bool DuplicateLooseMatch = false, bool RecordUsage = true,
    int ArchiveAlertPercent = AppSettings.DefaultArchiveAlertPercent, IReadOnlyDictionary<string, DateTimeOffset>? LastHandoffs = null,
    string? LastRunVersion = null, bool ChildTagsCollapsed = false, IReadOnlyDictionary<string, long>? LastMainTabs = null,
    bool ShowBuiltInTabs = true, int RecentTabCount = AppSettings.DefaultRecentTabCount)
{
    public const int DefaultTagCollapseRank = 1;

    // 決定ログ JA-3:「最近開いた」タブに出す件数(10 か 30)
    public const int DefaultRecentTabCount = 10;

    // 決定ログ EA-6: メインのドライブの空きがこの % を切ったら、起動時に知らせる(0 は知らせない)
    public const int DefaultArchiveAlertPercent = 10;

    // 畳めるのは順位 1〜4(順位 5 の下には欄がない)
    public const int MaxTagCollapseRank = 4;

    public static AppSettings Empty { get; } = new(null, []);
}

// 決定ログ BB-2・BB-4・BB-5: バックアップの PC ごとの設定。
// Folder は保存先、KeepOldGenerations は最新に加えて残す古い回の数(0〜30)、ReminderDays は前回から何日たったら起動時に知らせるか(0 は知らせない)。
// LastBackups はライブラリ ID ごとの前回のバックアップ
public sealed record BackupPreferences(string? Folder = null, int KeepOldGenerations = 5, int ReminderDays = 7,
    IReadOnlyDictionary<string, BackupRecord>? LastBackups = null)
{
    public static BackupPreferences Default { get; } = new();

    public BackupRecord? LastFor(Guid libraryId) => LastBackups?.GetValueOrDefault(libraryId.ToString("D"));
}

public sealed record BackupRecord(DateTimeOffset At, string Result);

// 決定ログ E-3: PC ごとの設定(%LOCALAPPDATA%\PdfManager\settings.json)
public sealed class AppSettingsStore(string directory)
{
    public const int MaxRecentLibraries = 10;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PdfManager");

    public string FilePath => Path.Combine(directory, "settings.json");

    // 設定ファイルが壊れていても起動できるように、読めなければ初期状態として扱う
    public AppSettings Load()
    {
        try
        {
            var settings = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions)
                : null;
            // JSON に recentLibraries が無い・null の場合も空の一覧として扱う
            return settings is null ? AppSettings.Empty : settings with { RecentLibraries = settings.RecentLibraries ?? [] };
        }
        catch (JsonException)
        {
            return AppSettings.Empty;
        }
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, JsonOptions));
    }

    public static AppSettings RememberOpened(AppSettings settings, string name, string libraryFilePath, Guid? id = null)
    {
        var recent = settings.RecentLibraries
            .Where(r => !SamePath(r.LibraryFilePath, libraryFilePath) && (id is null || r.Id != id))
            .Prepend(new RecentLibrary(name, libraryFilePath, id))
            .Take(MaxRecentLibraries)
            .ToList();
        return settings with { LastLibraryFilePath = libraryFilePath, RecentLibraries = recent };
    }

    public static AppSettings Forget(AppSettings settings, string libraryFilePath) => settings with
    {
        LastLibraryFilePath = SamePath(settings.LastLibraryFilePath, libraryFilePath) ? null : settings.LastLibraryFilePath,
        RecentLibraries = settings.RecentLibraries.Where(r => !SamePath(r.LibraryFilePath, libraryFilePath)).ToList(),
    };

    private static bool SamePath(string? a, string? b) =>
        a is not null && b is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}
