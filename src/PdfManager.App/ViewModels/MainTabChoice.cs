namespace PdfManager.App.ViewModels;

// メイン画面のタブ 1 つ(決定ログ IA-1〜IA-4)。Id が 0 は「すべて」(条件なし)。
// -1 は帯の右端に置く固定の「履歴」(決定ログ JA-2・JA-10)。-2 は前のバージョンの「お気に入り」タブで、今は別画面(決定ログ LA-2)
public sealed record MainTabChoice(long Id, string Name, IReadOnlyList<long> TagIds, IReadOnlyList<long> GroupIds)
{
    public static MainTabChoice All { get; } = new(0, Core.Catalog.MainTabRepository.AllTabName, [], []);

    public static MainTabChoice Recent { get; } = new(-1, "履歴", [], []);

    public bool IsRecent => Id == Recent.Id;
}
