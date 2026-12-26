namespace PdfManager.Core.Search;

public enum TagMatchMode
{
    All,
    Any,
}

public enum SortKey
{
    Registered,
    Title,
    Rating,
    ViewCount,
    LastViewed,
    Field,
}

// 項目 1 つ分の条件(決定ログ L-2)。型に合わせて使う値が決まる
public sealed record FieldCondition(long FieldId)
{
    // 文字:部分一致
    public string? Contains { get; init; }

    // 数値:範囲(片方だけでも可)
    public double? MinNumber { get; init; }

    public double? MaxNumber { get; init; }

    // 日付・年月:範囲(YYYY-MM-DD。年月は 1 日で表す)
    public string? MinDate { get; init; }

    public string? MaxDate { get; init; }

    // 選択肢:どれかに一致
    public IReadOnlySet<string>? AnyOf { get; init; }

    // 補助項目の値(表示する形。年月は 2026-10)のどれかに一致(決定ログ Q-6「登録された内容を選択」)
    public IReadOnlySet<string>? AnyOfDisplay { get; init; }
}

public sealed record SearchQuery
{
    public string Keywords { get; init; } = "";

    public TagMatchMode TagMode { get; init; } = TagMatchMode.All;

    public IReadOnlyCollection<long> IncludedTagIds { get; init; } = [];

    public IReadOnlyCollection<long> ExcludedTagIds { get; init; } = [];

    // 決定ログ IA-1・IA-2: メイン画面のタブの条件。どれかのタグが付いている文書だけ(空なら条件なし)。ほかの条件に重ねて効く
    public IReadOnlyCollection<long> ScopeTagIds { get; init; } = [];

    // 決定ログ JB-3: お気に入りだけ
    public bool FavoritesOnly { get; init; }

    // 決定ログ KA-8: 仮登録だけ
    public bool ProvisionalOnly { get; init; }

    // 決定ログ JA-1〜JA-3: 最近開いた順の上位 N 件(旧版も含む)だけを対象にし、開いた順(新しい順)に並べる。null なら使わない
    public int? RecentLimit { get; init; }

    // 決定ログ Q-5: タグが 1 つも付いていない(未設定)文書だけ
    public bool UntaggedOnly { get; init; }

    public IReadOnlyList<FieldCondition> FieldConditions { get; init; } = [];

    // 「★N 以上」(決定ログ L-4)
    public int? MinRating { get; init; }

    // 「★N だけ」のときの上限(決定ログ FA-4)
    public int? MaxRating { get; init; }

    public bool UnratedOnly { get; init; }

    public DateOnly? RegisteredFrom { get; init; }

    public DateOnly? RegisteredTo { get; init; }

    public DateOnly? LastViewedFrom { get; init; }

    public DateOnly? LastViewedTo { get; init; }

    public bool NeverViewedOnly { get; init; }

    // 決定ログ N-5: 初期状態は最新版だけ
    public bool IncludeOldVersions { get; init; }

    // 決定ログ S-6: 保存先での絞り込み。FilterByStorage が false なら「すべて」。StorageId は null がメイン、文字列がサブの ID
    public bool FilterByStorage { get; init; }

    public string? StorageId { get; init; }

    public SortKey Sort { get; init; } = SortKey.Registered;

    public long? SortFieldId { get; init; }

    public bool Descending { get; init; } = true;
}
