using System.IO;
using System.Windows;
using Microsoft.Win32;
using PdfManager.Core.Library;
using PdfManager.Core.Settings;

namespace PdfManager.App.Services;

public sealed record RecentLibraryItem(string Name, string LibraryFilePath, bool Exists, bool IsCurrent)
{
    public string Folder => Path.GetDirectoryName(LibraryFilePath) ?? LibraryFilePath;

    public string StatusText => !Exists ? "見つかりません" : IsCurrent ? "使用中" : "";
}

// ライブラリを開く・作るときの共通処理(SC-08 設定 / SC-09 ようこそ)
public sealed class LibraryActions(AppSettingsStore store)
{
    public AppSettings Settings { get; private set; } = store.Load();

    public IReadOnlyList<RecentLibraryItem> GetRecent(LibraryInfo? current) => Settings.RecentLibraries
        .Select(r => new RecentLibraryItem(
            r.Name,
            r.LibraryFilePath,
            File.Exists(r.LibraryFilePath),
            current is not null && string.Equals(r.LibraryFilePath, current.LibraryFilePath, StringComparison.OrdinalIgnoreCase)))
        .ToList();

    public async Task<LibraryInfo?> OpenAsync(string libraryFilePath, IUserDialogs dialogs)
    {
        LibraryInfo library;
        try
        {
            library = LibraryService.Open(libraryFilePath);
        }
        catch (LibraryException ex)
        {
            await dialogs.ShowErrorAsync(ex.Message, "ライブラリを開けません");
            return null;
        }

        if (!await ConfirmRemovableDriveAsync(library.RootFolder, dialogs))
        {
            return null;
        }
        Remember(library);
        return library;
    }

    public async Task<LibraryInfo?> BrowseAndOpenAsync(IUserDialogs dialogs)
    {
        var dialog = new OpenFileDialog
        {
            Title = "開くライブラリ(.pdflib)を選択",
            Filter = $"PdfManager ライブラリ (*{LibraryService.Extension})|*{LibraryService.Extension}",
        };
        return dialog.ShowDialog() == true ? await OpenAsync(dialog.FileName, dialogs) : null;
    }

    public LibraryInfo? Create(Window owner)
    {
        var window = new CreateLibraryWindow { Owner = owner };
        window.ShowDialog();
        if (window.CreatedLibrary is { } library)
        {
            Remember(library);
        }
        return window.CreatedLibrary;
    }

    public ViewPreferences View => Settings.View ?? ViewPreferences.Default;

    public void SaveView(ViewPreferences view)
    {
        Settings = Settings with { View = view };
        store.Save(Settings);
    }

    // 決定ログ R-5: 取り込み画面の「すべて登録」ボタン
    public bool ShowRegisterAll => Settings.ShowRegisterAll;

    public void SetShowRegisterAll(bool value)
    {
        Settings = Settings with { ShowRegisterAll = value };
        store.Save(Settings);
    }

    // 決定ログ AA-1: タグの欄を畳む順位(0 は畳まない)
    public int TagCollapseRank => Math.Clamp(Settings.TagCollapseRank, 0, AppSettings.MaxTagCollapseRank);

    public void SetTagCollapseRank(int value)
    {
        Settings = Settings with { TagCollapseRank = Math.Clamp(value, 0, AppSettings.MaxTagCollapseRank) };
        store.Save(Settings);
    }

    // 決定ログ BB-2・BB-4・BB-5: バックアップの設定
    public BackupPreferences Backup => Settings.Backup ?? BackupPreferences.Default;

    public void SetBackup(BackupPreferences value)
    {
        Settings = Settings with { Backup = value };
        store.Save(Settings);
    }

    // 決定ログ DF-3: タイトルの候補に PDF の文字から作ったものも出すか
    public bool UseTextTitleCandidates => Settings.UseTextTitleCandidates;

    public void SetUseTextTitleCandidates(bool value)
    {
        Settings = Settings with { UseTextTitleCandidates = value };
        store.Save(Settings);
    }

    // 決定ログ DH-2: 1 ページ目の重複チェックで「似ている」ものも出すか
    public bool DuplicateLooseMatch => Settings.DuplicateLooseMatch;

    public void SetDuplicateLooseMatch(bool value)
    {
        Settings = Settings with { DuplicateLooseMatch = value };
        store.Save(Settings);
    }

    // 決定ログ DA-5: 検索・閲覧の記録を残すか
    public bool RecordUsage => Settings.RecordUsage;

    public void SetRecordUsage(bool value)
    {
        Settings = Settings with { RecordUsage = value };
        store.Save(Settings);
    }

    // 決定ログ EA-6: メインのドライブの空きが何 % を切ったら起動時に知らせるか(0 は知らせない)
    public int ArchiveAlertPercent => Math.Clamp(Settings.ArchiveAlertPercent, 0, 50);

    public void SetArchiveAlertPercent(int value)
    {
        Settings = Settings with { ArchiveAlertPercent = Math.Clamp(value, 0, 50) };
        store.Save(Settings);
    }

    // 決定ログ EB-8: この PC で前回「受け渡し」を書き出した日時(ライブラリごと)
    public DateTimeOffset? LastHandoff(Guid libraryId) =>
        Settings.LastHandoffs?.TryGetValue(libraryId.ToString("D"), out var at) == true ? at : null;

    public void SetLastHandoff(Guid libraryId, DateTimeOffset at)
    {
        var handoffs = new Dictionary<string, DateTimeOffset>(Settings.LastHandoffs ?? new Dictionary<string, DateTimeOffset>())
        {
            [libraryId.ToString("D")] = at,
        };
        Settings = Settings with { LastHandoffs = handoffs };
        store.Save(Settings);
    }

    // USB への出力で前回選んだ出力先(次に開いたときの初めの値)
    public string? ExportFolder => Settings.ExportFolder;

    public void SetExportFolder(string folder)
    {
        Settings = Settings with { ExportFolder = folder };
        store.Save(Settings);
    }

    // 決定ログ JB-6・JA-3: 固定のタブを出すか、「最近開いた」の件数
    public bool ShowBuiltInTabs => Settings.ShowBuiltInTabs;

    public int RecentTabCount => Settings.RecentTabCount is 10 or 30 ? Settings.RecentTabCount : AppSettings.DefaultRecentTabCount;

    public void SetBuiltInTabs(bool show, int recentCount)
    {
        Settings = Settings with { ShowBuiltInTabs = show, RecentTabCount = recentCount is 10 or 30 ? recentCount : AppSettings.DefaultRecentTabCount };
        store.Save(Settings);
    }

    // 決定ログ IA-5: 前回開いていたメイン画面のタブ(ライブラリごと)
    public long? LastMainTab(Guid libraryId) =>
        Settings.LastMainTabs?.TryGetValue(libraryId.ToString("D"), out var id) == true ? id : null;

    public void SetLastMainTab(Guid libraryId, long tabId)
    {
        if (LastMainTab(libraryId) == tabId)
        {
            return;
        }
        var tabs = new Dictionary<string, long>(Settings.LastMainTabs ?? new Dictionary<string, long>())
        {
            [libraryId.ToString("D")] = tabId,
        };
        Settings = Settings with { LastMainTabs = tabs };
        store.Save(Settings);
    }

    // 決定ログ HC-7: 項目・タグ管理の「配下のタグ」の欄を畳んでいるか
    public bool ChildTagsCollapsed => Settings.ChildTagsCollapsed;

    public void SetChildTagsCollapsed(bool value)
    {
        if (Settings.ChildTagsCollapsed != value)
        {
            Settings = Settings with { ChildTagsCollapsed = value };
            store.Save(Settings);
        }
    }

    // 決定ログ HA-6: 前回起動したバージョンと比べ、上がっていれば「更新しました」の文を返す(今のバージョンを記録する)
    public string? CheckUpdated(string currentVersionText, bool afterUpdate)
    {
        var previous = Settings.LastRunVersion;
        if (previous != currentVersionText)
        {
            Settings = Settings with { LastRunVersion = currentVersionText };
            store.Save(Settings);
        }
        var current = Core.Update.ExeUpdater.ParseVersion(currentVersionText);
        var before = Core.Update.ExeUpdater.ParseVersion(previous);
        var updated = current is not null && (before is null ? afterUpdate : current > before);
        return updated
            ? $"バージョン {currentVersionText} に更新しました。" + (previous is not null && before < current ? $"(前のバージョン:{previous})" : "")
            : null;
    }

    public void Forget(string libraryFilePath)
    {
        Settings = AppSettingsStore.Forget(Settings, libraryFilePath);
        store.Save(Settings);
    }

    // 決定ログ E-7: 開いている間に取り外すとデータベースが壊れるおそれがあるため確認する
    public static async Task<bool> ConfirmRemovableDriveAsync(string folder, IUserDialogs dialogs) =>
        !LibraryService.IsOnRemovableOrNetworkDrive(folder)
        || await dialogs.ConfirmAsync(
            "取り外せるドライブです",
            $"このライブラリは USB メモリなどの取り外せるドライブにあります。\n{folder}\n\nアプリで開いている間は、ドライブを取り外さないでください(データが壊れるおそれがあります)。動作も遅くなることがあります。\n\n開きますか?",
            "開く");

    private void Remember(LibraryInfo library)
    {
        Settings = AppSettingsStore.RememberOpened(Settings, library.Name, library.LibraryFilePath, library.Id);
        store.Save(Settings);
    }
}
