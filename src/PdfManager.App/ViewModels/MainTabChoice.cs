namespace PdfManager.App.ViewModels;

// メイン画面のタブ 1 つ(決定ログ IA-1〜IA-4)。Id が 0 は「すべて」(条件なし)
public sealed record MainTabChoice(long Id, string Name, IReadOnlyList<long> TagIds, IReadOnlyList<long> GroupIds)
{
    public static MainTabChoice All { get; } = new(0, Core.Catalog.MainTabRepository.AllTabName, [], []);
}
