using System.Windows.Controls;

namespace PdfManager.App.ViewModels;

// メイン画面のタブ 1 つ(決定ログ IA-1〜IA-4)。Id が 0 は「すべて」(条件なし)。
// 負の Id は帯の右側に置く固定のタブ(決定ログ JA-2・JB-3):-1 が「履歴」(最近開いた PDF、右端)、-2 が「お気に入り」(決定ログ JA-10)
public sealed record MainTabChoice(long Id, string Name, IReadOnlyList<long> TagIds, IReadOnlyList<long> GroupIds)
{
    public static MainTabChoice All { get; } = new(0, Core.Catalog.MainTabRepository.AllTabName, [], []);

    public static MainTabChoice Recent { get; } = new(-1, "履歴", [], []);

    public static MainTabChoice Favorites { get; } = new(-2, "お気に入り", [], []);

    public bool IsRecent => Id == Recent.Id;

    public bool IsFavorites => Id == Favorites.Id;

    // 固定のタブは帯の右側に寄せる
    public Dock Dock => Id < 0 ? Dock.Right : Dock.Left;
}
