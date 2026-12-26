using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PdfManager.App.Services;
using PdfManager.Core.Analytics;
using PdfManager.Core.Catalog;
using PdfManager.Core.Database;
using PdfManager.Core.Documents;
using PdfManager.Core.Import;
using PdfManager.Core.Library;
using PdfManager.Core.Search;
using PdfManager.Core.Settings;
using PdfManager.Core.Storage;
using PdfManager.Core.Text;

namespace PdfManager.App.ViewModels;

// StorageName はサブにある文書だけ(決定ログ S-4)
public sealed record DocumentCard(DocumentEntry Entry, string ThumbnailPath, string? StorageName = null, bool IsOffline = false)
{
    public bool HasStorage => StorageName is not null;

    public string StorageText => IsOffline ? $"{StorageName}・未接続" : StorageName ?? "";

    public string Title => Entry.Title;

    public string FileName => Entry.FileName;

    // リスト表示の列(決定ログ L-9)
    public string RatingText => Entry.Rating == 0 ? "" : new string('★', Entry.Rating) + new string('☆', 5 - Entry.Rating);

    // 決定ログ Q-5: タグが 1 つもなければ「未設定」
    public string TagText => Entry.TagNames.Count == 0 ? "未設定" : string.Join("、", Entry.TagNames);

    public string RegisteredText => Entry.CreatedAt.ToLocalTime().ToString("yyyy/MM/dd");

    public string ViewCountText => Entry.ViewCount.ToString("N0");

    public string LastViewedText => Entry.LastViewedAt?.ToLocalTime().ToString("yyyy/MM/dd") ?? "";

    public string VersionText => Entry.VersionText;

    public bool HasVersion => Entry.SeriesId is not null;

    // 決定ログ V-4: 続きの位置(例:続き 2/3)
    public string ChainText => Entry.ChainText;

    public bool HasChain => Entry.ChainLength > 0;

    // 決定ログ JB-1・LA-1: お気に入り(♥)
    public bool IsFavorite => Entry.IsFavorite;

    // 決定ログ KA-4: 仮登録
    public bool IsProvisional => Entry.IsProvisional;
}

// 詳細エリアの「版の履歴」の 1 行(決定ログ N-6)
public sealed record VersionRow(VersionInfo Info, bool IsCurrent, bool IsLatest)
{
    public string Text => Info.DisplayName + (IsLatest ? "(最新)" : "");

    public string Sub => $"{Info.Title} ・ {Info.CreatedAt.ToLocalTime():yyyy/MM/dd}";
}

// 詳細エリアの「続き」「関連」の 1 行(決定ログ V-1)
public sealed record LinkRow(LinkedDocument Document, bool IsCurrent, string Position)
{
    public string Id => Document.Id;

    public string Text => Position.Length == 0 ? Document.Title : $"{Position} {Document.Title}";

    public string Sub => $"{Document.FileName} ・ {Document.CreatedAt.ToLocalTime():yyyy/MM/dd}" + (IsCurrent ? "(この PDF)" : "");
}

// 決定ログ J-7: 編集できない情報
public sealed record DetailInfo(string OriginalFileName, string PageCount, string FileSize, string Registered, string ViewCount, string LastViewed, string Storage);

// 決定ログ S-6: 保存先の絞り込みの選択肢。件数は今の結果(保存先の条件を除く)の中の件数
public sealed partial class StorageFilterOption(string name, bool isAll, string? storageId) : ObservableObject
{
    public bool IsAll => isAll;

    public string? StorageId => storageId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Label))]
    public partial int Count { get; set; }

    public string Label => $"{name}({Count:N0} 件)";

    // 画面の読み上げなどで、選択肢の名前として使われる
    public override string ToString() => Label;
}

public partial class MainViewModel : ObservableObject
{
    private const int MaxReportedProblems = 5;

    private static readonly IReadOnlyList<RatingFilterOption> RatingChoices =
    [
        new("指定しない", null, false),
        new("★5", 5, false),
        new("★4 以上", 4, false),
        new("★3 以上", 3, false),
        new("★2 以上", 2, false),
        new("★1 以上", 1, false),
        // 決定ログ FA-4: 分析画面の評価ごとの件数から絞り込むときにも使う
        new("★4 だけ", 4, false, 4),
        new("★3 だけ", 3, false, 3),
        new("★2 だけ", 2, false, 2),
        new("★1 だけ", 1, false, 1),
        new("未評価のみ", null, true),
    ];

    private readonly IUserDialogs _dialogs;
    private readonly Action<ViewPreferences> _saveView;
    private readonly StorageAccess _storage;
    private DocumentSearchIndex? _index;
    private List<DetailItem> _detailItems = [];
    private IReadOnlyDictionary<string, string?> _selectedStorages = new Dictionary<string, string?>();
    private bool _suspendSearch;
    private bool _loadingDetails;

    // initialTabId・saveTab:前回開いていたタブと、タブを切り替えたときの記録(決定ログ IA-5。PC ごと)
    public MainViewModel(DataFolder dataFolder, StorageAccess storage, IUserDialogs dialogs, ViewPreferences view, Action<ViewPreferences> saveView,
        long? initialTabId = null, Action<long>? saveTab = null, bool showBuiltInTabs = true, int recentCount = 10)
    {
        ShowBuiltInTabs = showBuiltInTabs;
        RecentCount = recentCount;
        DataFolder = dataFolder;
        _storage = storage;
        _initialTabId = initialTabId;
        _saveTab = saveTab;
        _storage.Changed += OnStorageChanged;
        _dialogs = dialogs;
        _saveView = saveView;
        Editor = new DocumentEditor(dialogs, showRatingAndMemo: true, showTagSections: false);
        Editor.Copied += what => ShowListMessage("コピー", $"{what}をコピーしました。");
        Editor.Edited += () =>
        {
            HasChanges = true;
            SaveMessage = null;
        };
        Editor.RatingSaver = SaveRatingAsync;
        // 決定ログ DB-2: タグ設定の画面から紐づけ・名前を直したら、すぐ保存して、編集中の内容は残したままタグの定義を読み直す
        Editor.CatalogWriter = action =>
        {
            using (var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath))
            {
                action(new CatalogRepository(connection));
            }
            ReloadCatalog();
            return true;
        };
        _suspendSearch = true;
        SelectedRatingFilter = RatingChoices[0];
        SortDescending = view.Descending;
        IsListView = view.ListView;
        _suspendSearch = false;
        Refresh(view);
    }

    public DataFolder DataFolder { get; }

    public DocumentEditor Editor { get; }

    // 決定ログ JA-3・JB-6: 設定画面で変えたあと、メイン画面に反映する(このあと Refresh する)
    public void SetTabPreferences(bool showBuiltInTabs, int recentCount)
    {
        ShowBuiltInTabs = showBuiltInTabs;
        RecentCount = recentCount;
    }

    // 絞り込みで一覧から消えても、編集中の対象は保つ
    public IReadOnlyList<string> SelectedIds { get; private set; } = [];

    // 一覧を作り直す直前(この間に起きる選択の変化は、利用者の操作ではないので無視してもらう)
    public event Action? ResultsReplacing;

    // 一覧を作り直したあとに、選択を戻すよう画面に頼む
    public event Action<IReadOnlyCollection<string>>? SelectionRestoreRequested;

    // ==== 絞り込み(決定ログ I-1〜I-6、L-1〜L-4) ====

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DocumentSummaryText), nameof(HasDocuments))]
    public partial long DocumentCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFields))]
    public partial IReadOnlyList<FieldFilter> FieldFilters { get; set; } = [];

    // すべてのタグの絞り込みの状態(項目の欄と「タグを検索」の欄で同じものを使う)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTags))]
    public partial IReadOnlyList<TagFilterItem> TagFilters { get; set; } = [];

    // 決定ログ Q-14: 左に常に表示する項目(タググループ)
    [ObservableProperty]
    public partial IReadOnlyList<TagItemSection> ItemSections { get; set; } = [];

    // 決定ログ Q-7: タグ名・グループ名での検索。空のときは、項目以外で絞り込みに使っているタグだけを表示する
    [ObservableProperty]
    public partial string OtherTagSearch { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<TagFilterItem> OtherTags { get; set; } = [];

    [ObservableProperty]
    public partial string OtherTagHint { get; set; } = "";

    // 決定ログ Q-5: タグが 1 つも付いていない PDF(未設定)だけ
    [ObservableProperty]
    public partial bool UntaggedOnly { get; set; }

    [ObservableProperty]
    public partial int UntaggedCount { get; set; }

    partial void OnOtherTagSearchChanged(string value) => UpdateOtherTags();

    partial void OnUntaggedOnlyChanged(bool value) => ApplySearch();

    // 決定ログ JB-3: お気に入りだけ(左の絞り込み)
    [ObservableProperty]
    public partial bool FavoritesOnly { get; set; }

    partial void OnFavoritesOnlyChanged(bool value) => ApplySearch();

    // 決定ログ KA-8: 仮登録だけ(左の絞り込み)
    [ObservableProperty]
    public partial bool ProvisionalOnly { get; set; }

    partial void OnProvisionalOnlyChanged(bool value) => ApplySearch();

    // 開いているタブの中の仮登録の件数(ほかの条件には左右されない、残りの数)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProvisionalOnlyText))]
    public partial int ProvisionalCount { get; set; }

    public string ProvisionalOnlyText => $"仮登録だけ({ProvisionalCount:N0} 件)";

    private void UpdateOtherTags()
    {
        var search = DocumentSearchIndex.Normalize(OtherTagSearch.Trim());
        var pinned = ItemSections.Select(s => s.Group.Id).ToHashSet();
        var hidden = 0;
        OtherTags = search.Length == 0
            ? TagFilters.Where(t => t.State != TagFilterState.None && (t.Tag.GroupId is not { } g || !pinned.Contains(g))).ToList()
            : WithoutUnused(TagFilters
                .Where(t => t.State != TagFilterState.None
                            || TagItemSection.Matches(t.Tag, search)
                            || DocumentSearchIndex.Normalize(t.Tag.GroupLabel).Contains(search, StringComparison.Ordinal)), out hidden);
        // 決定ログ GB-4: どの PDF にも付いていないタグを隠したときは知らせる
        var hiddenText = hidden > 0 ? $"PDF のないタグ {hidden} 個は隠しています。" : "";
        OtherTagHint = search.Length == 0
            ? "項目にないタグは、タグ名・グループ名で検索して絞り込めます。"
            : OtherTags.Count == 0 ? "見つかりません。" + hiddenText : hiddenText;
    }

    [ObservableProperty]
    public partial bool IsTagAny { get; set; }

    public IReadOnlyList<RatingFilterOption> RatingFilters => RatingChoices;

    [ObservableProperty]
    public partial RatingFilterOption SelectedRatingFilter { get; set; }

    [ObservableProperty]
    public partial string RegisteredFrom { get; set; } = "";

    [ObservableProperty]
    public partial string RegisteredTo { get; set; } = "";

    [ObservableProperty]
    public partial string? RegisteredError { get; set; }

    [ObservableProperty]
    public partial string LastViewedFrom { get; set; } = "";

    [ObservableProperty]
    public partial string LastViewedTo { get; set; } = "";

    [ObservableProperty]
    public partial string? LastViewedError { get; set; }

    [ObservableProperty]
    public partial bool NeverViewedOnly { get; set; }

    [ObservableProperty]
    public partial bool IncludeOldVersions { get; set; }

    // 決定ログ S-6: 初めは「すべて」
    [ObservableProperty]
    public partial IReadOnlyList<StorageFilterOption> StorageFilters { get; set; } = [];

    [ObservableProperty]
    public partial StorageFilterOption? SelectedStorageFilter { get; set; }

    // ==== サブライブラリ(決定ログ S-1、S-4) ====

    public LibraryStorage Storage => _storage.Storage;

    public bool HasSubs => Storage.Subs.Count > 0;

    public string SubStatusText => $"サブ {Storage.Subs.Count(s => s.IsWritable)}/{Storage.Subs.Count} 接続";

    // ==== 一覧(決定ログ L-5、L-9) ====

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultText), nameof(HasNoResults))]
    public partial IReadOnlyList<DocumentCard> Results { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<SortOption> SortOptions { get; set; } = [];

    [ObservableProperty]
    public partial SortOption? SelectedSort { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortDirectionText))]
    public partial bool SortDescending { get; set; }

    public string SortDirectionText => SortDescending ? "降順" : "昇順";

    [ObservableProperty]
    public partial bool IsListView { get; set; }

    public bool HasFields => FieldFilters.Count > 0;

    public bool HasTags => TagFilters.Count > 0;

    public bool HasDocuments => DocumentCount > 0;

    public bool IsFiltering => SearchText.Trim().Length > 0
        || TagFilters.Any(t => t.State != TagFilterState.None) || UntaggedOnly || FavoritesOnly || ProvisionalOnly
        || FieldFilters.Any(f => f.HasCondition)
        || SelectedRatingFilter != RatingChoices[0]
        || RegisteredFrom.Trim().Length > 0 || RegisteredTo.Trim().Length > 0
        || LastViewedFrom.Trim().Length > 0 || LastViewedTo.Trim().Length > 0 || NeverViewedOnly || IncludeOldVersions
        || SelectedStorageFilter is { IsAll: false };

    public bool HasNoResults => HasDocuments && Results.Count == 0;

    // 決定ログ FB-4: 絞っているときは「絞り込み中」と出す
    // 決定ログ IA-1: タブを開いているときの「全 N 件」は、そのタブの中の全件
    public string ResultText => IsFiltering
        ? $"{Results.Count:N0} 件(絞り込み中・{(SelectedTab.Id == 0 ? "" : $"「{SelectedTab.Name}」の")}全 {_tabDocumentCount:N0} 件)"
        : $"{Results.Count:N0} 件";

    // ==== 設定中の検索条件(決定ログ FB-1〜FB-3) ====

    private bool IsPinnedTag(TagFilterItem tag) => tag.Tag.GroupId is { } group && ItemSections.Any(s => s.Group.Id == group);

    // 「タグを検索」の欄:項目にないタグの含む・除外と、未設定
    public bool OtherTagsIsSet => UntaggedOnly || TagFilters.Any(t => t.State != TagFilterState.None && !IsPinnedTag(t));

    public bool FieldsIsSet => FieldFilters.Any(f => f.HasCondition);

    public bool RatingIsSet => SelectedRatingFilter != RatingChoices[0];

    public bool RegisteredIsSet => RegisteredFrom.Trim().Length > 0 || RegisteredTo.Trim().Length > 0;

    public bool LastViewedIsSet => LastViewedFrom.Trim().Length > 0 || LastViewedTo.Trim().Length > 0 || NeverViewedOnly;

    public bool StorageIsSet => SelectedStorageFilter is { IsAll: false };

    // 決定ログ FB-2: 一番上の帯に出す、設定中の条件の名前
    public string ActiveConditionsText
    {
        get
        {
            var names = new List<string>();
            if (SearchText.Trim().Length > 0) names.Add("キーワード");
            if (FavoritesOnly) names.Add("お気に入りだけ");
            if (ProvisionalOnly) names.Add("仮登録だけ");
            if (IncludeOldVersions) names.Add("旧版も表示");
            names.AddRange(ItemSections.Where(s => s.IsSet).Select(s => s.Group.Name));
            if (OtherTagsIsSet) names.Add(UntaggedOnly ? "未設定(タグなし)" : "タグ");
            if (FieldsIsSet) names.Add("補助項目");
            if (RatingIsSet) names.Add("評価");
            if (RegisteredIsSet) names.Add("登録日");
            if (LastViewedIsSet) names.Add("最終閲覧日");
            if (StorageIsSet) names.Add("保存先");
            return "検索条件が設定されています:" + string.Join("・", names);
        }
    }

    private void NotifyActiveConditions()
    {
        foreach (var section in ItemSections)
        {
            section.NotifyIsSet();
        }
        foreach (var name in new[] { nameof(OtherTagsIsSet), nameof(FieldsIsSet), nameof(RatingIsSet), nameof(RegisteredIsSet),
                     nameof(LastViewedIsSet), nameof(StorageIsSet), nameof(ActiveConditionsText) })
        {
            OnPropertyChanged(name);
        }
    }

    public string DocumentSummaryText => DocumentCount == 0
        ? "PDF はまだ登録されていません"
        : $"{DocumentCount:N0} 件の PDF が登録されています";

    // ==== 詳細 ====

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(CancelCommand))]
    public partial bool HasChanges { get; set; }

    // 決定ログ S-4・S-12: つながっていないサブの文書は表示のみ
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditable))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial string? ReadOnlyMessage { get; set; }

    public bool IsEditable => ReadOnlyMessage is null;

    // ==== 正式登録(決定ログ KA-5〜KA-7) ====

    // 選んでいる中に仮登録があるときだけ「正式登録」のチェックを出す
    public bool HasProvisionalSelection => _detailItems.Any(i => i.Detail.IsProvisional);

    public string ProvisionalText
    {
        get
        {
            var count = _detailItems.Count(i => i.Detail.IsProvisional);
            return _detailItems.Count == 1
                ? "この PDF は仮登録です。オンにして「保存」を押すと、正式登録になります(仮登録には戻せません)。"
                : $"選んでいる {_detailItems.Count:N0} 件のうち {count:N0} 件が仮登録です。オンにして「保存」を押すと、まとめて正式登録になります(仮登録には戻せません)。";
        }
    }

    // 「保存」を押したときに正式登録にするか
    [ObservableProperty]
    public partial bool MakeFormal { get; set; }

    partial void OnMakeFormalChanged(bool value)
    {
        if (!_loadingDetails)
        {
            HasChanges = true;
            SaveMessage = null;
        }
    }

    [ObservableProperty]
    public partial string? SaveMessage { get; set; }

    public bool HasSelection => _detailItems.Count > 0;

    public string SelectionText => _detailItems.Count switch
    {
        0 => "",
        1 => "選択中の PDF",
        _ => $"{_detailItems.Count} 件を選択中(入力した値は選択中の全件に入ります)",
    };

    public string? SelectedThumbnailPath => _detailItems is [var only] ? DataFolder.GetThumbnailPath(only.Detail.Id) : null;

    public DetailInfo? SelectedInfo => _detailItems is [var only] ? new DetailInfo(
        only.Detail.OriginalFileName,
        $"{only.Detail.PageCount:N0} ページ",
        FormatSize(only.Detail.FileSize),
        only.Detail.CreatedAt.ToLocalTime().ToString("yyyy/MM/dd HH:mm"),
        $"{only.Detail.ViewCount:N0} 回",
        only.Detail.LastViewedAt?.ToLocalTime().ToString("yyyy/MM/dd HH:mm") ?? "(まだ開いていません)",
        StorageText(_selectedStorages.GetValueOrDefault(only.Detail.Id))) : null;

    private string StorageText(string? storageId) => Storage.FindSub(storageId) is { } sub
        ? $"{sub.Name}({sub.StatusText})\n{sub.Folder}"
        : "メイン";

    // ==== 版の履歴(決定ログ N-1〜N-8) ====

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVersions), nameof(OldVersionNote))]
    public partial IReadOnlyList<VersionRow> Versions { get; set; } = [];

    [ObservableProperty]
    public partial string VersionLabel { get; set; } = "";

    public bool IsSingleSelection => _detailItems.Count == 1;

    public bool HasVersions => Versions.Count > 0;

    public DocumentDetail? SingleDetail => _detailItems is [var only] ? only.Detail : null;

    public string? OldVersionNote => Versions.FirstOrDefault(v => v.IsCurrent) is { IsLatest: false }
        ? $"これは旧版です(最新は{Versions[^1].Info.DisplayName})。"
        : null;

    partial void OnVersionLabelChanged(string value)
    {
        if (!_loadingDetails)
        {
            HasChanges = true;
            SaveMessage = null;
        }
    }

    // ==== メイン画面のタブ(決定ログ IA-1〜IA-10) ====

    private readonly Action<long>? _saveTab;
    private long? _initialTabId;
    private bool _switchingTab;

    // タブごとの検索条件と並び順(IA-5。アプリを閉じるまで覚える)。キーは「すべて」が 0
    private readonly Dictionary<long, (SavedSearchCondition Condition, SortOption? Sort, bool Descending)> _tabStates = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTabs))]
    public partial IReadOnlyList<MainTabChoice> Tabs { get; set; } = [MainTabChoice.All];

    [ObservableProperty]
    public partial MainTabChoice SelectedTab { get; set; } = MainTabChoice.All;

    // 決定ログ IA-3:「すべて」だけのときはタブの帯を出さない
    public bool HasTabs => Tabs.Count > 1 || ShowBuiltInTabs;

    // 決定ログ JB-6・LA-11: 固定の「履歴」タブを出すか(PC ごとの設定)。「お気に入り」は画面を開くボタンなので、いつも出す
    public bool ShowBuiltInTabs { get; set; } = true;

    public bool ShowRecentTab => ShowBuiltInTabs;

    // 左のタブの一覧で選んでいるもの。「履歴」は一覧の外のボタンなので null(一覧からの null は無視する)
    public MainTabChoice? ListTab
    {
        get => SelectedTab.IsRecent ? null : SelectedTab;
        set
        {
            if (value is not null)
            {
                SelectedTab = value;
            }
        }
    }

    [RelayCommand]
    private void ShowRecent() => SelectedTab = MainTabChoice.Recent;

    // 決定ログ JA-3:「最近開いた」タブに出す件数(10 か 30。PC ごとの設定)
    public int RecentCount { get; set; } = 10;

    [ObservableProperty]
    public partial bool IsRecentTab { get; set; }

    partial void OnSelectedTabChanged(MainTabChoice oldValue, MainTabChoice newValue)
    {
        IsRecentTab = newValue.IsRecent;
        OnPropertyChanged(nameof(ListTab));
    }

    // 決定ログ JA-6: 履歴の詳細の画面に出すもの(開いた順の最大 100 件)
    public IReadOnlyList<DocumentEntry> RecentHistory(int limit) => _index?.RecentlyViewed(limit) ?? [];

    // ==== お気に入り(決定ログ JB-1〜JB-5) ====

    // 一覧のカードの ♥ を押したとき。押したカードが選んでいるものに入っていれば、選んでいるものすべて
    [RelayCommand]
    private async Task ToggleFavoriteAsync(DocumentCard? card)
    {
        if (card is null)
        {
            return;
        }
        var ids = SelectedIds.Contains(card.Entry.Id) ? SelectedIds.ToList() : [card.Entry.Id];
        await SetFavoriteAsync(ids, !card.Entry.IsFavorite);
    }

    // 詳細エリアの「お気に入り」のボタン:選んでいるものがすべてお気に入りなら外し、そうでなければ付ける
    [RelayCommand]
    private Task ToggleSelectedFavoriteAsync() => SetFavoriteAsync(SelectedIds.ToList(), !SelectedAreFavorites);

    public bool SelectedAreFavorites => SelectedIds.Count > 0 && _index is not null
        && SelectedIds.All(id => Results.FirstOrDefault(r => r.Entry.Id == id)?.Entry.IsFavorite == true);

    public string FavoriteButtonText => SelectedAreFavorites ? "お気に入りから外す" : "お気に入りに追加";

    // dialogs:お気に入りの画面から呼ぶときは、その画面の上に確認を出す
    public async Task SetFavoriteAsync(IReadOnlyList<string> ids, bool favorite, IUserDialogs? dialogs = null)
    {
        if (ids.Count == 0)
        {
            return;
        }
        // 決定ログ LA-7: 外すとお気に入り専用のタグも消えて戻せないため、タグが付いているときだけ確かめる
        if (!favorite && FavoriteTagsOf(ids) is { Count: > 0 } tags
            && !await (dialogs ?? _dialogs).ConfirmAsync("お気に入りから外す",
                (ids.Count == 1 ? "この PDF を" : $"選んでいる {ids.Count:N0} 件を") + "お気に入りから外しますか?\n\n"
                + $"付けているお気に入りタグ({string.Join("、", tags.Take(5))}{(tags.Count > 5 ? $" ほか {tags.Count - 5} 個" : "")})も消えます。もう一度お気に入りにしても、タグは戻りません。", "外す"))
        {
            return;
        }
        // 決定ログ JB-2: すぐ保存する。詳細で編集中の内容はそのまま残す(評価のワンクリック保存と同じ、DL-1)
        await ChangeAsync(WithVersions(ids), connection => new DocumentRepository(connection).SetFavorite(ids, favorite));
        using (var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath))
        {
            _index = DocumentSearchIndex.Load(connection);
        }
        ApplySearch();
        OnPropertyChanged(nameof(SelectedAreFavorites));
        OnPropertyChanged(nameof(FavoriteButtonText));
        ShowListMessage("お気に入り", ids.Count == 1
            ? (favorite ? "お気に入りに追加しました。" : "お気に入りから外しました。")
            : $"{ids.Count} 件を{(favorite ? "お気に入りに追加しました" : "お気に入りから外しました")}。");
        FavoritesChanged?.Invoke();
    }

    // ==== お気に入りの画面(決定ログ LA-2〜LA-9) ====

    // お気に入りや一覧が変わったとき(お気に入りの画面を読み直してもらう)
    public event Action? FavoritesChanged;

    // お気に入りの PDF(最新版だけ、登録日の新しい順)
    public IReadOnlyList<DocumentCard> FavoriteCards(string keywords = "") =>
        _index?.Search(new SearchQuery { FavoritesOnly = true, Keywords = keywords }).Select(ToCard).ToList() ?? [];

    private DocumentCard ToCard(DocumentEntry e) => e.StorageId is null
        ? new DocumentCard(e, DataFolder.GetThumbnailPath(e.Id))
        : new DocumentCard(e, DataFolder.GetThumbnailPath(e.Id), Storage.StorageName(e.StorageId), !Storage.IsAvailable(e.StorageId));

    public IReadOnlyDictionary<string, IReadOnlyList<string>> LoadFavoriteTags()
    {
        using var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath);
        return new FavoriteTagRepository(connection).GetAll();
    }

    // お気に入り専用のタグの変更。サブにある文書は、サブにも書き込む
    public async Task ChangeFavoriteTagsAsync(IReadOnlyList<string> ids, Action<FavoriteTagRepository> change)
    {
        await ChangeAsync(WithVersions(ids), connection => change(new FavoriteTagRepository(connection)));
        FavoritesChanged?.Invoke();
    }

    private List<string> FavoriteTagsOf(IReadOnlyList<string> ids)
    {
        var all = LoadFavoriteTags();
        return FavoriteTagRepository.Order(WithVersions(ids).SelectMany(id => all.GetValueOrDefault(id) ?? []).Distinct()).ToList();
    }

    // 版の系列ごとに変わるので、サブへ書き込む対象に旧版も入れる
    private IReadOnlyList<string> WithVersions(IReadOnlyList<string> ids)
    {
        using var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath);
        return new SubLibraryRepository(connection).ExpandToSeries(ids);
    }

    // 決定ログ IA-6: 取り込むときに初めから付けておくタグ(タブの条件のタグが 1 つだけのとき)
    public string? TabPresetTagName => SelectedTab.TagIds is [var only] ? _tags.FirstOrDefault(t => t.Id == only)?.Name : null;

    // 開いているタブの中の全件(「絞り込み中・全 N 件」に使う)
    private int _tabDocumentCount;

    private void LoadTabs()
    {
        IReadOnlyList<MainTab> tabs;
        using (var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath))
        {
            tabs = new MainTabRepository(connection).GetAll();
        }
        var selectedId = _initialTabId ?? SelectedTab.Id;
        _initialTabId = null;
        _switchingTab = true;
        try
        {
            Tabs = [MainTabChoice.All, .. tabs.Select(t => new MainTabChoice(t.Id, t.Name, t.TagIds, t.GroupIds))];
            SelectedTab = selectedId == MainTabChoice.Recent.Id && ShowBuiltInTabs ? MainTabChoice.Recent : Tabs.FirstOrDefault(t => t.Id == selectedId) ?? MainTabChoice.All;
        }
        finally
        {
            _switchingTab = false;
        }
    }

    partial void OnSelectedTabChanging(MainTabChoice oldValue, MainTabChoice newValue)
    {
        if (!_switchingTab && _index is not null)
        {
            _tabStates[oldValue.Id] = (CurrentCondition(), SelectedSort, SortDescending);
        }
    }

    partial void OnSelectedTabChanged(MainTabChoice value)
    {
        if (_switchingTab || _index is null)
        {
            return;
        }
        _saveTab?.Invoke(value.Id);
        _suspendSearch = true;
        try
        {
            if (_tabStates.TryGetValue(value.Id, out var state))
            {
                ApplyCondition(state.Condition);
                if (state.Sort is { } sort)
                {
                    SelectedSort = SortOptions.FirstOrDefault(o => (o.Key, o.FieldId) == (sort.Key, sort.FieldId)) ?? SelectedSort;
                }
                SortDescending = state.Descending;
            }
            else
            {
                ApplyCondition(new SavedSearchCondition());
            }
            // 決定ログ IA-4: 左に出す項目をタブに合わせる
            LoadTagFilters(_tags, _groups);
        }
        finally
        {
            _suspendSearch = false;
        }
        UpdateOtherTags();
        ApplySearch();
    }

    // ==== 保存した検索(F-16、決定ログ X-1〜X-4) ====

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSavedSearches))]
    public partial IReadOnlyList<SavedSearch> SavedSearches { get; set; } = [];

    public bool HasSavedSearches => SavedSearches.Count > 0;

    private void LoadSavedSearches()
    {
        using var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath);
        SavedSearches = new SavedSearchRepository(connection).GetAll();
    }

    // 決定ログ X-1: 今の絞り込みの条件(画面に入力した形のまま)
    private SavedSearchCondition CurrentCondition() => new()
    {
        Keywords = SearchText,
        TagAny = IsTagAny,
        IncludedTagIds = TagFilters.Where(t => t.State == TagFilterState.Include).Select(t => t.Tag.Id).ToList(),
        ExcludedTagIds = TagFilters.Where(t => t.State == TagFilterState.Exclude).Select(t => t.Tag.Id).ToList(),
        UntaggedOnly = UntaggedOnly,
        FavoritesOnly = FavoritesOnly,
        ProvisionalOnly = ProvisionalOnly,
        Fields = FieldFilters.Where(f => f.HasCondition)
            .Select(f => new SavedFieldCondition(f.Field.Id, f.Text, f.From, f.To, f.Options.Where(o => o.IsChecked).Select(o => o.Value).ToList()))
            .ToList(),
        MinRating = SelectedRatingFilter.MinRating,
        MaxRating = SelectedRatingFilter.MaxRating,
        UnratedOnly = SelectedRatingFilter.UnratedOnly,
        RegisteredFrom = RegisteredFrom,
        RegisteredTo = RegisteredTo,
        LastViewedFrom = LastViewedFrom,
        LastViewedTo = LastViewedTo,
        NeverViewedOnly = NeverViewedOnly,
        IncludeOldVersions = IncludeOldVersions,
        FilterByStorage = SelectedStorageFilter is { IsAll: false },
        StorageId = SelectedStorageFilter is { IsAll: false } storage ? storage.StorageId : null,
    };

    public async Task SaveSearchAsync(string name)
    {
        if (!IsFiltering && !await _dialogs.ConfirmAsync("検索条件の保存", "絞り込みの条件がありません(すべての PDF を表示する条件になります)。保存しますか?", "保存する"))
        {
            return;
        }
        if (await RunSavedSearchAsync(r => r.Add(name, CurrentCondition())))
        {
            ShowListMessage("保存した検索", $"今の条件を「{NameNormalizer.Clean(name)}」として保存しました。");
        }
    }

    // 決定ログ X-4: 今の条件をすべて置き換える。消えたタグなどは外して知らせる
    public async Task ApplySavedSearchAsync(SavedSearch saved)
    {
        var missing = ApplyCondition(saved.Condition);
        UpdateOtherTags();
        ApplySearch();
        ShowListMessage("保存した検索", $"「{saved.Name}」の条件で絞り込みました。");
        if (missing > 0)
        {
            await _dialogs.ShowErrorAsync($"一部の条件は使えませんでした({missing} 件)。保存したあとで、タグ・補助項目・サブライブラリなどが削除された可能性があります。", "保存した検索");
        }
    }

    // 条件を画面の入力欄に入れる(検索はしない)。使えなかった条件の数を返す。保存した検索とタブの切り替え(IA-5)で使う
    private int ApplyCondition(SavedSearchCondition condition)
    {
        var missing = 0;
        var wasSuspended = _suspendSearch;
        _suspendSearch = true;
        try
        {
            foreach (var tag in TagFilters)
            {
                tag.State = TagFilterState.None;
            }
            foreach (var field in FieldFilters)
            {
                field.Clear();
            }
            SearchText = condition.Keywords;
            IsTagAny = condition.TagAny;
            var tags = TagFilters.ToDictionary(t => t.Tag.Id);
            foreach (var (ids, state) in new[] { (condition.IncludedTagIds, TagFilterState.Include), (condition.ExcludedTagIds, TagFilterState.Exclude) })
            {
                foreach (var id in ids)
                {
                    if (tags.TryGetValue(id, out var tag))
                    {
                        tag.State = state;
                    }
                    else
                    {
                        missing++;
                    }
                }
            }
            UntaggedOnly = condition.UntaggedOnly;
            FavoritesOnly = condition.FavoritesOnly;
            ProvisionalOnly = condition.ProvisionalOnly;
            foreach (var savedField in condition.Fields)
            {
                if (FieldFilters.FirstOrDefault(f => f.Field.Id == savedField.FieldId) is not { } field)
                {
                    missing++;
                    continue;
                }
                field.Text = savedField.Text;
                field.From = savedField.From;
                field.To = savedField.To;
                foreach (var value in savedField.Values)
                {
                    if (field.Options.FirstOrDefault(o => o.Value == value) is { } option)
                    {
                        option.IsChecked = true;
                    }
                    else
                    {
                        missing++;
                    }
                }
            }
            SelectedRatingFilter = RatingChoices.FirstOrDefault(r => r.MinRating == condition.MinRating && r.MaxRating == condition.MaxRating && r.UnratedOnly == condition.UnratedOnly) ?? RatingChoices[0];
            RegisteredFrom = condition.RegisteredFrom;
            RegisteredTo = condition.RegisteredTo;
            LastViewedFrom = condition.LastViewedFrom;
            LastViewedTo = condition.LastViewedTo;
            NeverViewedOnly = condition.NeverViewedOnly;
            IncludeOldVersions = condition.IncludeOldVersions;
            var storage = condition.FilterByStorage ? StorageFilters.FirstOrDefault(o => !o.IsAll && o.StorageId == condition.StorageId) : null;
            if (condition.FilterByStorage && storage is null)
            {
                missing++;
            }
            SelectedStorageFilter = storage ?? StorageFilters.FirstOrDefault();
        }
        finally
        {
            _suspendSearch = wasSuspended;
        }
        return missing;
    }

    public Task RenameSavedSearchAsync(SavedSearch saved, string name) => RunSavedSearchAsync(r => r.Rename(saved.Id, name));

    public Task MoveSavedSearchAsync(SavedSearch saved, int offset) => RunSavedSearchAsync(r => r.Move(saved.Id, offset));

    public async Task DeleteSavedSearchAsync(SavedSearch saved)
    {
        if (await _dialogs.ConfirmAsync("保存した検索の削除", $"「{saved.Name}」を削除しますか?(PDF は削除されません)", "削除する"))
        {
            await RunSavedSearchAsync(r => r.Delete(saved.Id));
        }
    }

    private async Task<bool> RunSavedSearchAsync(Action<SavedSearchRepository> action)
    {
        try
        {
            using (var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath))
            {
                action(new SavedSearchRepository(connection));
            }
            LoadSavedSearches();
            return true;
        }
        catch (CatalogException ex)
        {
            await _dialogs.ShowErrorAsync(ex.Message, "保存した検索");
            return false;
        }
    }

    // ==== 続き・関連(決定ログ V-1〜V-8) ====

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChain))]
    public partial IReadOnlyList<LinkRow> ChainRows { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRelated))]
    public partial IReadOnlyList<LinkRow> RelatedRows { get; set; } = [];

    public bool HasChain => ChainRows.Count > 0;

    public bool HasRelated => RelatedRows.Count > 0;

    private void LoadLinks(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        if (_detailItems is not [var only])
        {
            ChainRows = [];
            RelatedRows = [];
            return;
        }
        var links = new LinkRepository(connection);
        var chain = links.GetChain(only.Detail.Id);
        ChainRows = chain.Select((d, i) => new LinkRow(d, d.Id == only.Detail.Id, $"{i + 1}/{chain.Count}")).ToList();
        RelatedRows = links.GetRelated(only.Detail.Id).Select(d => new LinkRow(d, false, "")).ToList();
    }

    // 文書選択の画面の候補(決定ログ V-3)。自分自身と、すでにつながっているものは除く
    public IReadOnlyList<DocumentEntry> LinkCandidates(bool forChain)
    {
        if (_index is null || SingleDetail is not { } current)
        {
            return [];
        }
        var related = RelatedRows.Select(r => r.Id).ToHashSet();
        // 決定ログ DK-1: 別の続きに入っている PDF も選べる。同じ続きの中の PDF は選べない
        var sameChain = ChainRows.Select(r => r.Id).ToHashSet();
        return _index.Search(new SearchQuery { IncludeOldVersions = true })
            .Where(e => e.Id != current.Id && (forChain ? !sameChain.Contains(e.Id) : !related.Contains(e.Id)))
            .ToList();
    }

    // 決定ログ DK-2: 今の文書の第 1 グループ(順位 1)のタグ
    public IReadOnlyList<(long Id, string Name)> FirstRankTagsOfCurrent()
    {
        if (SingleDetail is not { } current)
        {
            return [];
        }
        using var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath);
        var catalog = new CatalogRepository(connection);
        var firstRank = catalog.GetGroups().Where(g => g.Rank == 1).Select(g => g.Id).ToHashSet();
        return catalog.GetTags()
            .Where(t => current.TagIds.Contains(t.Id) && t.GroupId is { } g && firstRank.Contains(g))
            .Select(t => (t.Id, t.Name))
            .ToList();
    }

    // 決定ログ DK-1: つなぐと切れてしまうつながりがあれば、切ってよいか確かめる。やめたら false
    public async Task<bool> ConfirmChainCutAsync(string kind, string otherId)
    {
        if (kind == "related")
        {
            return true;
        }
        using var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath);
        var links = new LinkRepository(connection);
        if (links.LinkToCut(otherId, asNext: kind == "next") is not { } cut)
        {
            return true;
        }
        var titles = new DocumentRepository(connection).GetDetails([otherId, cut]).ToDictionary(d => d.Id, d => d.Title);
        var (other, cutTitle) = (titles.GetValueOrDefault(otherId, ""), titles.GetValueOrDefault(cut, ""));
        var message = kind == "next"
            ? $"「{other}」は「{cutTitle}」の次につながっています。\n\n「{cutTitle}」とのつながりを切って、「{other}」とその後ろをまとめてつなぎますか?"
            : $"「{other}」の次に「{cutTitle}」がつながっています。\n\n「{cutTitle}」とのつながりを切って、「{other}」とその前をまとめてつなぎますか?";
        return await _dialogs.ConfirmAsync("続きをつなぐ", message, "切ってつなぐ");
    }

    // kind は "previous"(前をつなぐ)・"next"(次をつなぐ)・"related"(関連を追加)
    public async Task LinkAsync(string kind, string otherId)
    {
        if (SingleDetail is not { } current || !await EnsureEditableAsync([current.Id, otherId], "続き・関連"))
        {
            return;
        }
        try
        {
            await ChangeAsync(AffectedByLinks(current.Id, otherId), connection =>
            {
                var links = new LinkRepository(connection);
                switch (kind)
                {
                    case "previous":
                        links.InsertPrevious(current.Id, otherId);
                        break;
                    case "next":
                        links.InsertNext(current.Id, otherId);
                        break;
                    default:
                        links.AddRelated(current.Id, otherId);
                        break;
                }
            });
        }
        catch (InvalidOperationException ex)
        {
            await _dialogs.ShowErrorAsync(ex.Message, "続き・関連");
        }
        Refresh();
    }

    // 決定ログ V-1・V-6: 続きから外す(前後をつなぎ直す)/関連から外す
    public async Task UnlinkAsync(string otherId, bool fromChain)
    {
        if (SingleDetail is not { } current)
        {
            return;
        }
        var row = (fromChain ? ChainRows : RelatedRows).First(r => r.Id == otherId);
        var message = fromChain
            ? $"「{row.Document.Title}」を続きから外しますか?\n前後の PDF は、そのままつなぎ直します。"
            : $"「{row.Document.Title}」を関連から外しますか?";
        if (!await EnsureEditableAsync([current.Id, otherId], "続き・関連") || !await _dialogs.ConfirmAsync("続き・関連", message, "外す"))
        {
            return;
        }
        await ChangeAsync(AffectedByLinks(current.Id, otherId), connection =>
        {
            var links = new LinkRepository(connection);
            if (fromChain)
            {
                links.RemoveFromChain(otherId);
            }
            else
            {
                links.RemoveRelated(current.Id, otherId);
            }
        });
        Refresh();
    }

    // つなぎ方が変わる文書(サブライブラリへの書き込み用):両方と、それぞれの前後
    private IReadOnlyCollection<string> AffectedByLinks(params string[] ids)
    {
        using var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath);
        var links = new LinkRepository(connection);
        return ids.Concat(ids.Select(links.PreviousOf)).Concat(ids.Select(links.NextOf)).OfType<string>().Distinct().ToList();
    }

    // 決定ログ V-5: ビューアの「前へ」「次へ」
    public (LinkedDocument? Previous, LinkedDocument? Next) ChainNeighbors(string documentId)
    {
        using var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath);
        var links = new LinkRepository(connection);
        var chain = links.GetChain(documentId).ToList();
        var index = chain.FindIndex(d => d.Id == documentId);
        return index < 0 ? (null, null) : (index > 0 ? chain[index - 1] : null, index < chain.Count - 1 ? chain[index + 1] : null);
    }

    // 決定ログ N-8
    public async Task DetachVersionAsync(string documentId)
    {
        var row = Versions.First(v => v.Info.DocumentId == documentId);
        if (!await EnsureEditableAsync([documentId], "版から外す")
            || !await _dialogs.ConfirmAsync("版から外す", $"{row.Info.DisplayName}「{row.Info.Title}」を版から外し、独立した PDF に戻しますか?\n残りの版は第 1 版から番号を付け直します。", "外す"))
        {
            return;
        }
        await ChangeAsync([documentId], connection => new VersionRepository(connection).Detach(documentId));
        Refresh();
    }

    // 決定ログ N-1②
    public async Task GroupAsVersionsAsync(IReadOnlyList<string> documentIds)
    {
        if (documentIds.Count < 2)
        {
            await _dialogs.ShowErrorAsync("版としてまとめるには、一覧で 2 件以上を選んでください(Ctrl・Shift で複数選択)。", "版としてまとめる");
            return;
        }
        // 決定ログ S-7: 版の系列がメインとサブにまたがらないようにする
        if (StorageIdsOf(documentIds).Values.Distinct().Count() > 1)
        {
            await _dialogs.ShowErrorAsync("保存先(メイン・サブ)が違う PDF は、版としてまとめられません。先に「保存先を移す」で同じ保存先にそろえてください。", "版としてまとめる");
            return;
        }
        if (!await EnsureEditableAsync(documentIds, "版としてまとめる")
            || !await _dialogs.ConfirmAsync("版としてまとめる",
                $"選んだ {documentIds.Count} 件(と、それらがすでに属している版)を 1 つの版にまとめますか?\n登録日の古い順に第 1 版、第 2 版…と番号を付けます。", "まとめる"))
        {
            return;
        }
        await ChangeAsync(documentIds, connection => new VersionRepository(connection).Group(documentIds));
        Refresh();
        // 旧版になって一覧から消えたものは選択から外す(詳細エリアに最新版の版の履歴が出るように)
        var visible = SelectedIds.Where(id => Results.Any(c => c.Entry.Id == id)).ToList();
        if (visible.Count != SelectedIds.Count)
        {
            SetSelection(visible);
        }
    }

    // ==== サブライブラリにある文書の扱い(決定ログ S-4、S-10、S-12) ====

    public IReadOnlyDictionary<string, string?> StorageIdsOf(IEnumerable<string> documentIds)
    {
        using var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath);
        return new SubLibraryRepository(connection).GetStorageIds(documentIds);
    }

    // つながっていないサブの文書が含まれていれば、理由を表示して false を返す
    public async Task<bool> EnsureEditableAsync(IEnumerable<string> documentIds, string title)
    {
        if (StorageIdsOf(documentIds).Values.Distinct().FirstOrDefault(s => !Storage.IsAvailable(s)) is { } unavailable)
        {
            await _dialogs.ShowErrorAsync(Storage.UnavailableMessage(unavailable), title);
            return false;
        }
        return true;
    }

    // 変更の前後で、サブに印を付けて書き込む。書き込めなかったことは知らせるが、メインの変更はそのまま
    // ==== 分析画面のための記録(決定ログ DA-1〜DA-5) ====

    // 設定(この PC)の「検索・閲覧の記録を残す」
    public bool RecordUsage { get; set; } = true;

    private System.Windows.Threading.DispatcherTimer? _searchRecordTimer;
    private string? _lastRecordedSearch;

    // 決定ログ DA-2: 入力するたびに結果が変わるので、3 秒止まったときに 1 回と数える
    private void QueueSearchRecord()
    {
        if (!RecordUsage)
        {
            return;
        }
        if (_searchRecordTimer is null)
        {
            _searchRecordTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _searchRecordTimer.Tick += (_, _) => FlushSearchRecord();
        }
        _searchRecordTimer.Stop();
        _searchRecordTimer.Start();
    }

    // 待っている検索を記録する。キーワードも含むタグもないとき、前と同じ条件のときは数えない
    private void FlushSearchRecord()
    {
        if (_searchRecordTimer is not { IsEnabled: true } timer)
        {
            return;
        }
        timer.Stop();
        var keywords = SearchText.Trim();
        var tags = TagFilters.Where(t => t.State == TagFilterState.Include).Select(t => t.Tag.Name).Order(StringComparer.Ordinal).ToList();
        var key = DocumentSearchIndex.Normalize(keywords) + "\n" + string.Join("\n", tags);
        if ((keywords.Length == 0 && tags.Count == 0) || key == _lastRecordedSearch)
        {
            return;
        }
        _lastRecordedSearch = key;
        try
        {
            using var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath);
            UsageAnalytics.RecordSearch(connection, keywords, tags, Results.Count, DateTimeOffset.UtcNow, UsageAnalytics.CurrentPc);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // 記録できなくても検索には影響しない
        }
    }

    // 決定ログ DA-9: 分析画面から、キーワードやタグで検索する(ほかの条件は外す)
    public void SearchFromAnalytics(string? keywords, string? tagName)
    {
        ClearConditions();
        if (tagName is not null && TagFilters.FirstOrDefault(t => t.Tag.Name == tagName) is { } tag)
        {
            tag.State = TagFilterState.Include;
        }
        SearchText = keywords ?? "";
        UpdateOtherTags();
        ApplySearch();
    }

    // 決定ログ FA-4: 分析画面の評価ごとの件数から、その評価だけ(0 は未評価)で絞る。ほかの条件は外す
    public void SearchByRating(int rating)
    {
        ClearConditions();
        SelectedRatingFilter = rating switch
        {
            0 => RatingChoices.First(r => r.UnratedOnly),
            5 => RatingChoices.First(r => r.MinRating == 5 && !r.UnratedOnly),
            _ => RatingChoices.FirstOrDefault(r => r.MinRating == rating && r.MaxRating == rating) ?? RatingChoices[0],
        };
    }

    // 決定ログ DL-1〜DL-3: 星を押したら、選んでいる全件の評価だけをすぐ保存する。ほかの欄の保存していない変更はそのまま残す
    private async Task SaveRatingAsync(int rating)
    {
        var items = _detailItems.ToList();
        var ids = items.Select(i => i.Detail.Id).ToList();
        if (ids.Count == 0 || !await EnsureEditableAsync(ids, "評価を保存できません"))
        {
            // 保存できないときは、表示を保存されている評価に戻す
            LoadDetailsKeepingEdits(items);
            return;
        }
        await ChangeAsync(ids, connection => new DocumentRepository(connection).SetRating(ids, rating, DateTimeOffset.UtcNow));
        using (var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath))
        {
            _index = DocumentSearchIndex.Load(connection);
        }
        ApplySearch();
        SaveMessage = rating == 0
            ? (ids.Count == 1 ? "評価を外しました。" : $"{ids.Count} 件の評価を外しました。")
            : (ids.Count == 1 ? $"評価(★{rating})を保存しました。" : $"{ids.Count} 件の評価(★{rating})を保存しました。");
    }

    // 評価だけを保存されている値に戻す(ほかの欄の入力はそのまま)
    private void LoadDetailsKeepingEdits(IReadOnlyList<DetailItem> items)
    {
        foreach (var item in items)
        {
            item.Rating = item.Detail.Rating;
        }
        Editor.Reload();
    }

    private async Task ChangeAsync(IReadOnlyCollection<string> documentIds, Action<Microsoft.Data.Sqlite.SqliteConnection> change)
    {
        var token = await _storage.RunAsync(s => s.BeginChange(documentIds));
        using (var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath))
        {
            change(connection);
        }
        await ReportSubProblemsAsync(await _storage.RunAsync(s => s.CompleteChange(token)));
    }

    private async Task ReportSubProblemsAsync(IReadOnlyList<string> problems)
    {
        if (problems.Count > 0)
        {
            await _dialogs.ShowErrorAsync(string.Join("\n\n", problems.Take(MaxReportedProblems)), "サブライブラリ");
        }
    }

    // ビューアで開く PDF の場所。つながっていなければ理由を表示して null(決定ログ S-4)
    public async Task<IReadOnlyDictionary<string, string>> ResolvePdfPathsAsync(IReadOnlyCollection<string> documentIds)
    {
        var storages = StorageIdsOf(documentIds);
        var paths = new Dictionary<string, string>();
        foreach (var (id, storageId) in storages)
        {
            if (Storage.GetDataFolder(storageId) is { } folder)
            {
                paths[id] = folder.GetPdfPath(id);
            }
        }
        if (storages.FirstOrDefault(s => !paths.ContainsKey(s.Key)) is { Key: not null } missing)
        {
            await _dialogs.ShowErrorAsync(Storage.UnavailableMessage(missing.Value), "開けません");
        }
        return paths;
    }

    // 決定ログ S-3・S-7: 見積もりと確認。移さないときは null
    public async Task<MovePlan?> PrepareMoveAsync(IReadOnlyList<string> documentIds, string? targetId)
    {
        if (documentIds.Count == 0)
        {
            return null;
        }
        var plan = await _storage.RunAsync(s => s.PlanMove(documentIds, targetId));
        var targetName = Storage.StorageName(targetId);
        if (plan.Count == 0)
        {
            await _dialogs.ShowErrorAsync($"選んだ PDF はすでに「{targetName}」にあります。", "保存先を移す");
            return null;
        }
        if (plan.UnavailableStorages.Count > 0)
        {
            await _dialogs.ShowErrorAsync(
                $"次の保存先がつながっていないため、移せません。\n\n・{string.Join("\n・", plan.UnavailableStorages)}\n\n外付け HDD などをつないでから、もう一度操作してください。",
                "保存先を移す");
            return null;
        }
        if (!plan.HasEnoughSpace)
        {
            await _dialogs.ShowErrorAsync($"「{targetName}」のドライブの空き容量が足りません。\n移す PDF:{FormatSize(plan.Bytes)}\n空き容量:{FormatSize(plan.FreeBytes ?? 0)}", "保存先を移す");
            return null;
        }
        var series = plan.Count > plan.SelectedCount ? $"\n版の系列ごと移すため、選んだ {plan.SelectedCount} 件より多くなります。" : "";
        var shared = SharedSubNote(StorageIdsOf(plan.DocumentIds).Values, "移す");
        return await _dialogs.ConfirmAsync("保存先を移す",
                $"{plan.Count} 件の PDF(合計 {FormatSize(plan.Bytes)})を「{targetName}」へ移しますか?{series}\n\nコピーして中身が同じことを確かめてから、元の場所の PDF を消します。{shared}",
                "移す")
            ? plan
            : null;
    }

    // 決定ログ EB-5・S-14: ほかの PC でも使っているサブから移す・削除するときは、確認の画面で知らせる
    private string SharedSubNote(IEnumerable<string?> storageIds, string action)
    {
        var notes = storageIds.OfType<string>().Distinct()
            .Select(id => (Name: Storage.StorageName(id), Others: Storage.OtherUsers(id)))
            .Where(x => x.Others.Count > 0)
            .Select(x => $"・「{x.Name}」:{string.Join("、", x.Others.Select(u => $"{u.Pc}({u.LastUsed.ToLocalTime():yyyy/MM/dd})"))}")
            .ToList();
        return notes.Count == 0 ? ""
            : $"\n\n次のサブライブラリは、ほかの PC でも使っています。{action}と、その PC では次にサブをつないだときに一覧から外れます。\n{string.Join("\n", notes)}";
    }

    public async Task ReportMoveAsync(MoveResult result, string? targetId)
    {
        Refresh();
        ShowListMessage("保存先を移す", (result.Cancelled ? "途中で止めました。" : "") + $"{result.Moved} 件を「{Storage.StorageName(targetId)}」へ移しました。");
        if (result.Problems.Count > 0)
        {
            await _dialogs.ShowErrorAsync("次の PDF は移せませんでした。\n\n" + string.Join("\n", result.Problems.Take(MaxReportedProblems)), "保存先を移す");
        }
    }

    private void OnStorageChanged()
    {
        UpdateStorageFilters();
        OnPropertyChanged(nameof(HasSubs));
        OnPropertyChanged(nameof(SubStatusText));
        ApplySearch();
        UpdateReadOnly();
        OnPropertyChanged(nameof(SelectedInfo));
    }

    private void UpdateStorageFilters()
    {
        var previous = SelectedStorageFilter;
        _suspendSearch = true;
        try
        {
            StorageFilters =
            [
                new("すべて", true, null),
                new("メイン", false, null),
                .. Storage.Subs.Select(s => new StorageFilterOption(s.Name, false, s.Id)),
            ];
            SelectedStorageFilter = StorageFilters.FirstOrDefault(o => previous is not null && o.IsAll == previous.IsAll && o.StorageId == previous.StorageId)
                ?? StorageFilters[0];
        }
        finally
        {
            _suspendSearch = false;
        }
    }

    private void UpdateReadOnly()
    {
        var unavailable = _selectedStorages.Values.Where(s => !Storage.IsAvailable(s)).ToList();
        ReadOnlyMessage = unavailable.Count == 0
            ? null
            : Storage.FindSub(unavailable[0]) is { } sub
                ? $"保存先「{sub.Name}」が{(sub.Status == SubLibraryStatus.NotFound ? "つながっていない" : "使えない")}ため、表示のみです(編集・削除・開くことはできません)。"
                : "保存先のサブライブラリが登録されていないため、表示のみです。";
    }

    // 起動時と、取り込み画面・項目タグ管理画面を閉じたとき、保存したときに呼ぶ
    public void Refresh() => Refresh(null);

    private void Refresh(ViewPreferences? initialView)
    {
        _suspendSearch = true;
        try
        {
            using var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath);
            var catalog = new CatalogRepository(connection);
            // 補助項目(年月・日付・数値・文字、決定ログ Q-6)。選択肢型はタググループに変わったため使わない
            var fields = catalog.GetFields().Where(f => f.Type != FieldType.Select).ToList();
            var tags = catalog.GetTags();
            var groups = catalog.GetGroups();
            LoadTabs();
            LoadTagFilters(tags, groups);

            var currentSort = SelectedSort is { } sort ? (sort.Key, sort.FieldId)
                : initialView is not null && Enum.TryParse<SortKey>(initialView.Sort, out var key) ? (key, initialView.SortFieldId)
                : (SortKey.Registered, null);
            SortOptions =
            [
                new(SortKey.Registered, null, "登録日"),
                new(SortKey.Title, null, "タイトル"),
                new(SortKey.Rating, null, "評価"),
                new(SortKey.ViewCount, null, "閲覧数"),
                new(SortKey.LastViewed, null, "最終閲覧日"),
                .. fields.Select(f => new SortOption(SortKey.Field, f.Id, $"補助項目:{f.Name}")),
            ];
            // 項目での並び替えは、項目が見つからなければ登録日に戻す
            SelectedSort = SortOptions.FirstOrDefault(o => (o.Key, o.FieldId) == currentSort) ?? SortOptions[0];

            Editor.SetCatalog(fields, groups, tags, new DocumentRepository(connection).GetFileNames());
            _index = DocumentSearchIndex.Load(connection);
            // 補助項目は、入っている値から選べるようにする(決定ログ Q-6)
            var previous = FieldFilters.ToDictionary(f => f.Field.Id);
            FieldFilters = fields.Select(f => new FieldFilter(f, previous.GetValueOrDefault(f.Id), _index.DistinctFieldValues(f.Id), ApplySearch)).ToList();
        }
        finally
        {
            _suspendSearch = false;
        }
        UpdateStorageFilters();
        LoadSavedSearches();
        DocumentCount = _index.Count;
        UpdateSetAsideCounts();
        ApplySearch();
        LoadDetails();
        FavoritesChanged?.Invoke();
    }

    // ==== 保留・削除予定の件数(決定ログ DD-6・DD-7) ====

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeldButtonText), nameof(HasHeld))]
    public partial int HeldCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteButtonText), nameof(HasDeletePending))]
    public partial int DeletePendingCount { get; set; }

    public string HeldButtonText => $"保留({HeldCount})";

    public bool HasHeld => HeldCount > 0;

    public string DeleteButtonText => $"削除予定({DeletePendingCount} 件)";

    public bool HasDeletePending => DeletePendingCount > 0;

    public void UpdateSetAsideCounts()
    {
        var store = new SetAsideStore(DataFolder);
        HeldCount = store.Count(SetAsideKind.Hold);
        DeletePendingCount = store.Count(SetAsideKind.Delete);
    }

    private IReadOnlyList<TagSummary> _tags = [];
    private IReadOnlyList<TagGroup> _groups = [];

    private void LoadTagFilters(IReadOnlyList<TagSummary> tags, IReadOnlyList<TagGroup> groups)
    {
        _tags = tags;
        _groups = groups;
        var states = TagFilters.ToDictionary(t => t.Tag.Id, t => t.State);
        TagFilters = tags.Select(t => new TagFilterItem(t, states.GetValueOrDefault(t.Id), ApplySearch)).ToList();
        // 決定ログ Q-14: 項目(左に常に表示するタググループ)。決定ログ IA-4: タブで選んだ項目だけ(選んでいなければすべて)
        var searches = ItemSections.ToDictionary(s => s.Group.Id, s => s.Search);
        var tabGroups = SelectedTab.GroupIds;
        ItemSections = groups.Where(g => g.IsPinned && (tabGroups.Count == 0 || tabGroups.Contains(g.Id))).OrderBy(g => g.PinOrder).ThenBy(g => g.Id)
            .Select(g =>
            {
                var items = WithoutUnused(TagFilters.Where(t => t.Tag.GroupId == g.Id), out var hidden);
                return new TagItemSection(g, InTreeOrder(items)) { Search = searches.GetValueOrDefault(g.Id, ""), HiddenCount = hidden };
            })
            .ToList();
        UpdateOtherTags();
    }

    // 決定ログ GB-1〜GB-3: どの PDF にも付いていないタグは出さない。含む・除外にしているタグと、出すタグの大分類は残す
    private static List<TagFilterItem> WithoutUnused(IEnumerable<TagFilterItem> items, out int hidden)
    {
        var list = items.ToList();
        var parents = list.ToDictionary(i => i.Tag.Id, i => i.Tag.ParentTagId);
        var keep = list.Where(i => i.Tag.UsageCount > 0 || i.State != TagFilterState.None).Select(i => i.Tag.Id).ToHashSet();
        foreach (var id in keep.ToList())
        {
            keep.UnionWith(Core.Catalog.TagTree.Ancestors(id, parents));
        }
        var kept = list.Where(i => keep.Contains(i.Tag.Id)).ToList();
        hidden = list.Count - kept.Count;
        return kept;
    }

    // 決定ログ EC-4: 子のタグを親のすぐ下に並べ、字下げの深さを付ける(同じ親の中は名前の順)
    private static List<TagFilterItem> InTreeOrder(IEnumerable<TagFilterItem> items)
    {
        var list = items.ToList();
        var position = list.Select((item, i) => (item, i)).ToDictionary(x => x.item, x => x.i);
        var ordered = Core.Catalog.TagTree.Order(list,
            i => i.Tag.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            i => i.Tag.ParentTagId?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Comparer<TagFilterItem>.Create((a, b) => position[a].CompareTo(position[b])));
        foreach (var (item, depth) in ordered)
        {
            item.Depth = depth;
        }
        return ordered.Select(o => o.Item).ToList();
    }

    // 決定ログ DB-2: タグの定義だけを読み直す(詳細で編集中の内容と、今の検索結果はそのまま)
    private void ReloadCatalog()
    {
        _suspendSearch = true;
        try
        {
            using var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath);
            var catalog = new CatalogRepository(connection);
            var fields = catalog.GetFields().Where(f => f.Type != FieldType.Select).ToList();
            var tags = catalog.GetTags();
            var groups = catalog.GetGroups();
            LoadTagFilters(tags, groups);
            Editor.SetCatalog(fields, groups, tags, new DocumentRepository(connection).GetFileNames());
            _index = DocumentSearchIndex.Load(connection);
        }
        finally
        {
            _suspendSearch = false;
        }
    }

    // 決定ログ I-5: 入力するたびにすぐ結果を更新する
    partial void OnSearchTextChanged(string value) => ApplySearch();

    partial void OnIsTagAnyChanged(bool value) => ApplySearch();

    partial void OnSelectedRatingFilterChanged(RatingFilterOption value) => ApplySearch();

    partial void OnRegisteredFromChanged(string value) => ApplySearch();

    partial void OnRegisteredToChanged(string value) => ApplySearch();

    partial void OnLastViewedFromChanged(string value) => ApplySearch();

    partial void OnLastViewedToChanged(string value) => ApplySearch();

    partial void OnNeverViewedOnlyChanged(bool value) => ApplySearch();

    partial void OnIncludeOldVersionsChanged(bool value) => ApplySearch();

    partial void OnSelectedStorageFilterChanged(StorageFilterOption? value) => ApplySearch();

    partial void OnSelectedSortChanged(SortOption? value) => OnViewChanged();

    partial void OnSortDescendingChanged(bool value) => OnViewChanged();

    partial void OnIsListViewChanged(bool value) => SaveView();

    [RelayCommand]
    private void ToggleSortDirection() => SortDescending = !SortDescending;

    [RelayCommand]
    private void ShowList(string mode) => IsListView = mode == "list";

    private void OnViewChanged()
    {
        SaveView();
        ApplySearch();
    }

    private void SaveView()
    {
        if (!_suspendSearch && SelectedSort is { } sort)
        {
            _saveView(new ViewPreferences(sort.StoredKey, sort.FieldId, SortDescending, IsListView));
        }
    }

    [RelayCommand]
    private void ClearConditions()
    {
        _suspendSearch = true;
        try
        {
            foreach (var tag in TagFilters.Where(t => t.State != TagFilterState.None))
            {
                tag.State = TagFilterState.None;
            }
            foreach (var field in FieldFilters)
            {
                field.Clear();
            }
            SearchText = "";
            IsTagAny = false;
            SelectedRatingFilter = RatingChoices[0];
            RegisteredFrom = RegisteredTo = LastViewedFrom = LastViewedTo = "";
            NeverViewedOnly = false;
            IncludeOldVersions = false;
            UntaggedOnly = false;
            FavoritesOnly = false;
            ProvisionalOnly = false;
            SelectedStorageFilter = StorageFilters.FirstOrDefault();
        }
        finally
        {
            _suspendSearch = false;
        }
        UpdateOtherTags();
        ApplySearch();
    }

    private void ApplySearch()
    {
        if (_index is null || _suspendSearch)
        {
            return;
        }
        var query = new SearchQuery
        {
            Keywords = SearchText,
            TagMode = IsTagAny ? TagMatchMode.Any : TagMatchMode.All,
            IncludedTagIds = TagFilters.Where(t => t.State == TagFilterState.Include).Select(t => t.Tag.Id).ToList(),
            ExcludedTagIds = TagFilters.Where(t => t.State == TagFilterState.Exclude).Select(t => t.Tag.Id).ToList(),
            // 決定ログ IA-1・IA-2: 開いているタブの条件を重ねる
            ScopeTagIds = SelectedTab.TagIds,
            // 決定ログ JA-3: 固定の「履歴」タブ
            RecentLimit = SelectedTab.IsRecent ? RecentCount : null,
            FavoritesOnly = FavoritesOnly,
            ProvisionalOnly = ProvisionalOnly,
            UntaggedOnly = UntaggedOnly,
            FieldConditions = FieldFilters.Select(f => f.ToCondition()).OfType<FieldCondition>().ToList(),
            MinRating = SelectedRatingFilter.MinRating,
            MaxRating = SelectedRatingFilter.MaxRating,
            UnratedOnly = SelectedRatingFilter.UnratedOnly,
            RegisteredFrom = ParseDate(RegisteredFrom, out var registeredFromError),
            RegisteredTo = ParseDate(RegisteredTo, out var registeredToError),
            LastViewedFrom = ParseDate(LastViewedFrom, out var viewedFromError),
            LastViewedTo = ParseDate(LastViewedTo, out var viewedToError),
            NeverViewedOnly = NeverViewedOnly,
            IncludeOldVersions = IncludeOldVersions,
            Sort = SelectedSort?.Key ?? SortKey.Registered,
            SortFieldId = SelectedSort?.FieldId,
            Descending = SortDescending,
        };
        RegisteredError = registeredFromError ?? registeredToError;
        LastViewedError = viewedFromError ?? viewedToError;
        var tabQuery = new SearchQuery
        {
            ScopeTagIds = SelectedTab.TagIds,
            RecentLimit = SelectedTab.IsRecent ? RecentCount : null,
        };
        _tabDocumentCount = SelectedTab.Id == 0 ? (int)DocumentCount : _index.Search(tabQuery).Count;
        // 「旧版も表示する」のときは、旧版の仮登録も数える(チェックしたときの件数と合わせる)
        ProvisionalCount = _index.Search(tabQuery with { ProvisionalOnly = true, IncludeOldVersions = IncludeOldVersions }).Count;

        // 決定ログ S-6: 保存先の件数は、保存先の条件だけを除いた結果の中で数える
        var withoutStorage = _index.Search(query);
        var storageCounts = DocumentSearchIndex.CountStorages(withoutStorage);
        foreach (var option in StorageFilters)
        {
            option.Count = option.IsAll ? withoutStorage.Count : storageCounts.GetValueOrDefault(option.StorageId ?? "");
        }
        var results = SelectedStorageFilter is { IsAll: false } storage
            ? withoutStorage.Where(e => e.StorageId == storage.StorageId).ToList()
            : withoutStorage;
        ResultsReplacing?.Invoke();
        Results = results.Select(ToCard).ToList();

        // 決定ログ L-3: 今の結果の中での件数
        var tagCounts = DocumentSearchIndex.CountTags(results);
        foreach (var tag in TagFilters)
        {
            tag.Count = tagCounts.GetValueOrDefault(tag.Tag.Id);
        }
        UntaggedCount = DocumentSearchIndex.CountUntagged(results);
        foreach (var field in FieldFilters)
        {
            field.UpdateCounts(DocumentSearchIndex.CountFieldValues(results, field.Field.Id));
        }

        OnPropertyChanged(nameof(IsFiltering));
        OnPropertyChanged(nameof(ResultText));
        NotifyActiveConditions();
        QueueSearchRecord();
        SelectionRestoreRequested?.Invoke(SelectedIds.ToList());
    }

    private static DateOnly? ParseDate(string text, out string? error)
    {
        error = null;
        try
        {
            return FieldValues.Parse(FieldType.Date, text)?.Date is { } date ? DateOnly.ParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null;
        }
        catch (CatalogException ex)
        {
            error = ex.Message;
            return null;
        }
    }
    public void SetSelection(IReadOnlyList<string> ids)
    {
        SelectedIds = ids;
        LoadDetails();
    }

    private void LoadDetails()
    {
        using (var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath))
        {
            _detailItems = new DocumentRepository(connection).GetDetails(SelectedIds.ToList())
                .Select(d => new DetailItem(d, FieldFilters.Select(f => f.Field).ToList(), Editor.TagKeyOf))
                .ToList();
            _selectedStorages = new SubLibraryRepository(connection).GetStorageIds(_detailItems.Select(d => d.Detail.Id));
        }
        UpdateReadOnly();
        Editor.SetTargets(_detailItems);
        _loadingDetails = true;
        using (var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath))
        {
            var versions = _detailItems is [var only] ? new VersionRepository(connection).GetVersions(only.Detail.Id) : [];
            Versions = versions.Select(v => new VersionRow(v, v.DocumentId == _detailItems[0].Detail.Id, v == versions[^1])).ToList();
            VersionLabel = Versions.FirstOrDefault(v => v.IsCurrent)?.Info.Label ?? "";
            LoadLinks(connection);
        }
        MakeFormal = false;
        _loadingDetails = false;
        HasChanges = false;
        // 保存したときは、この後で「保存しました」を表示し直す
        SaveMessage = null;
        OnPropertyChanged(nameof(IsSingleSelection));
        OnPropertyChanged(nameof(SingleDetail));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(SelectedThumbnailPath));
        OnPropertyChanged(nameof(SelectedInfo));
        OnPropertyChanged(nameof(SelectedAreFavorites));
        OnPropertyChanged(nameof(FavoriteButtonText));
        OnPropertyChanged(nameof(HasProvisionalSelection));
        OnPropertyChanged(nameof(ProvisionalText));
    }

    // 選択を変える前・別の画面を開く前・閉じる前に呼ぶ。false なら操作をやめる(決定ログ J-1)
    public async Task<bool> ResolvePendingChangesAsync()
    {
        if (!HasChanges)
        {
            return true;
        }
        switch (await _dialogs.AskPendingChangesAsync())
        {
            case PendingChangesChoice.Save:
                return await SaveChangesAsync();
            case PendingChangesChoice.Discard:
                LoadDetails();
                return true;
            default:
                return false;
        }
    }

    private bool CanSaveOrCancel() => HasChanges;

    private bool CanSave() => HasChanges && IsEditable;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task SaveAsync() => SaveChangesAsync();

    [RelayCommand(CanExecute = nameof(CanSaveOrCancel))]
    private void Cancel()
    {
        LoadDetails();
        SaveMessage = null;
    }

    private async Task<bool> SaveChangesAsync()
    {
        var items = _detailItems.ToList();
        var label = VersionLabel;
        var hasVersions = HasVersions;
        var formalIds = MakeFormal ? items.Where(i => i.Detail.IsProvisional).Select(i => i.Detail.Id).ToList() : [];
        var saved = await DetailSaver.SaveAsync(DataFolder, _storage, _dialogs, Editor, items, connection =>
        {
            if (items is [var single] && hasVersions)
            {
                new VersionRepository(connection).SetLabel(single.Detail.Id, label);
            }
            new DocumentRepository(connection).MakeFormal(formalIds, DateTimeOffset.UtcNow);
        });
        if (!saved)
        {
            return false;
        }
        HasChanges = false;
        Refresh();
        SaveMessage = (items.Count == 1 ? "保存しました。" : $"{items.Count} 件を保存しました。")
            + (formalIds.Count == 0 ? "" : items.Count == 1 ? "正式登録にしました。" : $"{formalIds.Count} 件を正式登録にしました。");
        return true;
    }

    // ==== ビューア・削除(決定ログ K-1〜K-5) ====

    [ObservableProperty]
    public partial bool IsListMessageOpen { get; set; }

    [ObservableProperty]
    public partial string ListMessage { get; set; } = "";

    [ObservableProperty]
    public partial string ListMessageTitle { get; set; } = "";

    public void ShowListMessage(string title, string message)
    {
        ListMessageTitle = title;
        ListMessage = message;
        IsListMessageOpen = true;
    }

    // 決定ログ K-3: タブで新しく開いたとき
    public async void RecordView(string documentId)
    {
        // 決定ログ DA-2: 結果から PDF を開いたら、待っている検索をその時点で 1 回と数える
        FlushSearchRecord();
        await ChangeAsync([documentId], connection =>
        {
            new DocumentRepository(connection).RecordView(documentId, DateTimeOffset.UtcNow);
            // 決定ログ DA-1・DA-4: 開いた記録(PC の名前つき)
            if (RecordUsage)
            {
                UsageAnalytics.RecordView(connection, documentId, DateTimeOffset.UtcNow, UsageAnalytics.CurrentPc);
            }
        });
        // 決定ログ JA-3:「最近開いた」タブを開いているときは、開いた PDF を先頭に出すため読み直す
        if (IsRecentTab)
        {
            using (var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath))
            {
                _index = DocumentSearchIndex.Load(connection);
            }
            ApplySearch();
        }
        // 編集中の内容を消さないよう、保存していない変更がないときだけ表示を更新する
        if (!HasChanges && SelectedIds.Contains(documentId))
        {
            LoadDetails();
        }
    }

    // 決定ログ K-5: 確認してすぐ削除する。beforeDelete でビューアのタブを閉じてもらう
    public Task DeleteSelectedAsync(Action<IReadOnlyCollection<string>> beforeDelete) =>
        DeleteDocumentsAsync(_detailItems.Select(i => i.Detail).ToList(), beforeDelete);

    // 決定ログ DH-6: 重複チェックの画面から、選んだ文書を削除する。消したら true
    public async Task<bool> DeleteDocumentsAsync(IReadOnlyList<string> documentIds, Action<IReadOnlyCollection<string>> beforeDelete)
    {
        List<DocumentDetail> details;
        using (var connection = PdfManagerDatabase.Open(DataFolder.DatabasePath))
        {
            details = new DocumentRepository(connection).GetDetails(documentIds).ToList();
        }
        return await DeleteDocumentsAsync(details, beforeDelete);
    }

    private async Task<bool> DeleteDocumentsAsync(List<DocumentDetail> targets, Action<IReadOnlyCollection<string>> beforeDelete)
    {
        // 決定ログ S-10: つながっていないサブの PDF はごみ箱に入れられないため、削除できない
        if (targets.Count == 0 || !await EnsureEditableAsync(targets.Select(t => t.Id), "削除できません"))
        {
            return false;
        }
        var remover = new DocumentRemover(DataFolder);
        var storages = StorageIdsOf(targets.Select(t => t.Id));
        var subject = targets.Count == 1 ? $"「{targets[0].Title}」" : $"{targets.Count} 件の PDF";
        var detail = remover.UsesRecycleBin
            ? "PDF 本体はファイル名を付けて Windows のごみ箱に移します(ごみ箱から元に戻せます)。"
            : "ライブラリが USB メモリなどにあるため、ごみ箱は使えません。PDF 本体も完全に削除され、元に戻せません。";
        if (!await _dialogs.ConfirmAsync("削除の確認",
                $"{subject}を削除しますか?\n\n{detail}\nタイトル・タグ・項目・メモなどの情報は元に戻せません。{SharedSubNote(storages.Values, "削除する")}", "削除する"))
        {
            return false;
        }

        var ids = targets.Select(t => t.Id).ToList();
        beforeDelete(ids);
        var problems = new List<string>();
        var deleted = 0;
        // 決定ログ V-6: 続きの前後をつなぎ直すため、前後の文書もサブへ書き込む対象にする
        await ChangeAsync(AffectedByLinks([.. ids]), _ =>
        {
            foreach (var target in targets)
            {
                try
                {
                    remover.Delete(target.Id, target.FileName, Storage.GetDataFolder(storages.GetValueOrDefault(target.Id)));
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    problems.Add($"・{target.Title}:{ex.Message}");
                }
            }
        });

        // 詳細で開いている文書を消したときは、選択と編集中の内容を外す
        if (SelectedIds.Any(ids.Contains))
        {
            HasChanges = false;
            SelectedIds = [];
        }
        Refresh();
        ShowListMessage("削除", $"{deleted} 件を削除しました。" + (remover.UsesRecycleBin && deleted > 0 ? "PDF 本体は Windows のごみ箱にあります。" : ""));
        if (problems.Count > 0)
        {
            await _dialogs.ShowErrorAsync("次の PDF は削除できませんでした(ほかのアプリで開いている可能性があります)。\n\n" + string.Join("\n", problems.Take(MaxReportedProblems)), "削除できませんでした");
        }
        return deleted > 0;
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        _ => $"{Math.Max(1, bytes / 1024.0):0} KB",
    };
}
