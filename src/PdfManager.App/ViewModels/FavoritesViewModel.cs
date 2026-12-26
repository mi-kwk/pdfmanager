using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PdfManager.App.Services;
using PdfManager.Core.Catalog;
using PdfManager.Core.Documents;
using PdfManager.Core.Search;

namespace PdfManager.App.ViewModels;

// お気に入りの画面のカード 1 枚
public sealed record FavoriteCard(DocumentCard Card, IReadOnlyList<string> Tags)
{
    public string Id => Card.Entry.Id;

    public string Title => Card.Title;

    public string ThumbnailPath => Card.ThumbnailPath;

    public bool IsProvisional => Card.IsProvisional;

    public string TagText => Tags.Count == 0 ? "タグなし" : string.Join("、", Tags);
}

// 左の専用タグ 1 つ(件数は、お気に入りすべての中の件数)。Name が null は「タグなし」
public sealed partial class FavoriteTagFilter(string? name, int count, bool isChecked, Action changed) : ObservableObject
{
    public string? Name => name;

    public string Label => name ?? "タグなし";

    public int Count => count;

    // 「タグなし」は名前の変更・削除ができない
    public bool CanEdit => name is not null;

    [ObservableProperty]
    public partial bool IsChecked { get; set; } = isChecked;

    partial void OnIsCheckedChanged(bool value) => changed();
}

// 右の、選んでいる PDF に付いているタグ。一部だけに付いているときは件数を添える
public sealed record AssignedFavoriteTag(string Name, int Count, int Total)
{
    public string Label => Count == Total ? Name : $"{Name}({Count}/{Total} 件)";
}

// SC-25 お気に入り(決定ログ LA-2〜LA-8)。変更はメイン画面の ViewModel を通して保存する(サブへの書き込みと一覧の更新をそろえるため)
public sealed partial class FavoritesViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly IUserDialogs _dialogs;
    private IReadOnlyList<FavoriteCard> _all = [];
    private bool _reloading;

    public FavoritesViewModel(MainViewModel main, IUserDialogs dialogs)
    {
        _main = main;
        _dialogs = dialogs;
        Reload();
    }

    // 一覧を作り直したあと、選択を戻すよう画面に頼む
    public event Action<IReadOnlyCollection<string>>? SelectionRestoreRequested;

    [ObservableProperty]
    public partial string Keywords { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<FavoriteTagFilter> Tags { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultText), nameof(EmptyText))]
    public partial IReadOnlyList<FavoriteCard> Results { get; set; } = [];

    public bool IsFiltering => Keywords.Trim().Length > 0 || Tags.Any(t => t.IsChecked);

    public string ResultText => IsFiltering ? $"{Results.Count:N0} 件(全 {_all.Count:N0} 件)" : $"{Results.Count:N0} 件";

    public string EmptyText => Results.Count > 0 ? ""
        : _all.Count == 0 ? "お気に入りの PDF はまだありません。メイン画面で ♡ を押すと、ここに出ます。" : "条件に合う PDF がありません。";

    // ==== 選択と、付いているタグ ====

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectionText), nameof(SelectedThumbnailPath), nameof(HasSingleSelection))]
    public partial IReadOnlyList<FavoriteCard> Selected { get; set; } = [];

    public bool HasSelection => Selected.Count > 0;

    public bool HasSingleSelection => Selected.Count == 1;

    public string SelectionText => Selected is [var only] ? only.Title : $"{Selected.Count:N0} 件を選択中";

    public string? SelectedThumbnailPath => Selected is [var only] ? only.ThumbnailPath : null;

    [ObservableProperty]
    public partial IReadOnlyList<AssignedFavoriteTag> AssignedTags { get; set; } = [];

    // 使ったことのあるタグのうち、選んでいる PDF にまだ付いていない(一部だけに付いているものも)もの
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSuggestedTags))]
    public partial IReadOnlyList<string> SuggestedTags { get; set; } = [];

    public bool HasSuggestedTags => SuggestedTags.Count > 0;

    [ObservableProperty]
    public partial string NewTagName { get; set; } = "";

    partial void OnKeywordsChanged(string value) => ApplyFilter();

    partial void OnSelectedChanged(IReadOnlyList<FavoriteCard> value) => UpdateTagsOfSelection();

    private void UpdateTagsOfSelection()
    {
        var total = Selected.Count;
        AssignedTags = FavoriteTagRepository.Order(Selected.SelectMany(c => c.Tags).Distinct())
            .Select(n => new AssignedFavoriteTag(n, Selected.Count(c => c.Tags.Contains(n)), total)).ToList();
        SuggestedTags = total == 0 ? []
            : Tags.Select(t => t.Name).OfType<string>().Where(n => !Selected.All(c => c.Tags.Contains(n))).ToList();
    }

    // お気に入りやタグが変わったとき・この画面に戻ったときに読み直す(選んでいるタグと PDF は保つ)
    public void Reload()
    {
        var tagsById = _main.LoadFavoriteTags();
        _all = _main.FavoriteCards().Select(c => new FavoriteCard(c, tagsById.GetValueOrDefault(c.Entry.Id) ?? [])).ToList();
        var isChecked = Tags.Where(t => t.IsChecked).Select(t => t.Label).ToHashSet();
        var names = FavoriteTagRepository.Order(_all.SelectMany(c => c.Tags).Distinct());
        var untagged = _all.Count(c => c.Tags.Count == 0);
        var tags = names.Select(n => new FavoriteTagFilter(n, _all.Count(c => c.Tags.Contains(n)), isChecked.Contains(n), ApplyFilter)).ToList();
        if (untagged > 0)
        {
            tags.Add(new FavoriteTagFilter(null, untagged, Tags.Any(t => t.Name is null && t.IsChecked), ApplyFilter));
        }
        Tags = tags;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        if (_reloading)
        {
            return;
        }
        var selected = Selected.Select(c => c.Id).ToHashSet();
        IEnumerable<FavoriteCard> cards = _all;
        if (Keywords.Trim().Length > 0)
        {
            // タイトル・ファイル名・ふつうのタグ・メモはメイン画面と同じ検索、お気に入りタグはここで探す
            var matched = _main.FavoriteCards(Keywords).Select(c => c.Entry.Id).ToHashSet();
            var terms = DocumentSearchIndex.Normalize(Keywords).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            cards = cards.Where(c => matched.Contains(c.Id)
                || terms.All(t => c.Tags.Any(n => DocumentSearchIndex.Normalize(n).Contains(t, StringComparison.Ordinal))));
        }
        // 決定ログ LA-5: 選んだタグのどれかが付いているもの
        if (Tags.Where(t => t.IsChecked).ToList() is { Count: > 0 } chosen)
        {
            cards = cards.Where(c => chosen.Any(t => t.Name is null ? c.Tags.Count == 0 : c.Tags.Contains(t.Name)));
        }
        Results = cards.ToList();
        Selected = Results.Where(c => selected.Contains(c.Id)).ToList();
        SelectionRestoreRequested?.Invoke(selected);
        OnPropertyChanged(nameof(ResultText));
        ShowAllCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(IsFiltering))]
    private void ShowAll()
    {
        _reloading = true;
        Keywords = "";
        foreach (var tag in Tags)
        {
            tag.IsChecked = false;
        }
        _reloading = false;
        ApplyFilter();
    }

    // ==== 付ける・外す(LA-6)、名前の変更・削除(LA-8) ====

    [RelayCommand]
    private async Task AddTagAsync(string? name)
    {
        var target = name ?? NewTagName;
        if (Selected.Count == 0 || target.Trim().Length == 0)
        {
            return;
        }
        var ids = Selected.Select(c => c.Id).ToList();
        if (await ChangeAsync(ids, tags => tags.Add(ids, target)) && name is null)
        {
            NewTagName = "";
        }
    }

    [RelayCommand]
    private Task RemoveTagAsync(AssignedFavoriteTag? tag)
    {
        var ids = Selected.Select(c => c.Id).ToList();
        return tag is null ? Task.CompletedTask : ChangeAsync(ids, tags => tags.Remove(ids, tag.Name));
    }

    public async Task RenameTagAsync(string name)
    {
        if (_dialogs.AskText("お気に入りタグの名前の変更", "新しい名前(同じ名前のタグがあれば、1 つにまとまります)", name) is { } newName && newName.Trim() != name)
        {
            await ChangeAsync(DocumentsWith(name), tags => tags.Rename(name, newName));
        }
    }

    public async Task DeleteTagAsync(string name)
    {
        var count = _all.Count(c => c.Tags.Contains(name));
        if (await _dialogs.ConfirmAsync("お気に入りタグの削除", $"お気に入りタグ「{name}」を削除しますか?\n{count:N0} 件の PDF から外れます(PDF はお気に入りのままです)。", "削除する"))
        {
            await ChangeAsync(DocumentsWith(name), tags => tags.Delete(name));
        }
    }

    [RelayCommand]
    private Task UnfavoriteAsync() => _main.SetFavoriteAsync(Selected.Select(c => c.Id).ToList(), favorite: false, _dialogs);

    private IReadOnlyList<string> DocumentsWith(string name) => _all.Where(c => c.Tags.Contains(name)).Select(c => c.Id).ToList();

    private async Task<bool> ChangeAsync(IReadOnlyList<string> ids, Action<FavoriteTagRepository> change)
    {
        try
        {
            await _main.ChangeFavoriteTagsAsync(ids, change);
            return true;
        }
        catch (CatalogException ex)
        {
            await _dialogs.ShowErrorAsync(ex.Message, "お気に入りタグ");
            return false;
        }
    }
}
