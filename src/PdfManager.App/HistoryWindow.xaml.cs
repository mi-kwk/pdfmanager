using System.Windows;
using PdfManager.App.Services;
using PdfManager.Core.Search;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace PdfManager.App;

// 履歴の詳細(決定ログ JA-6)。最近開いた PDF を最大 100 件、開いた日時と回数つきで出す
public partial class HistoryWindow : FluentWindow
{
    public const int MaxItems = 100;

    private readonly Action<IReadOnlyList<(string Id, string Title, string FileName)>> _open;

    public HistoryWindow(IReadOnlyList<DocumentEntry> entries, Action<IReadOnlyList<(string Id, string Title, string FileName)>> open)
    {
        InitializeComponent();
        WindowPlacement.KeepOnScreen(this);
        SystemThemeWatcher.Watch(this);
        _open = open;
        var rows = entries.Select(e => new Row(e)).ToList();
        HistoryList.ItemsSource = rows;
        SummaryText.Text = rows.Count == 0
            ? "まだ PDF を開いていません。"
            : $"最近開いた PDF を、開いた順に {rows.Count:N0} 件表示しています(最大 {MaxItems} 件)。";
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        var selected = HistoryList.SelectedItems.Cast<Row>().Select(r => (r.Entry.Id, r.Entry.Title, r.Entry.FileName)).ToList();
        if (selected.Count > 0)
        {
            _open(selected);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private sealed class Row(DocumentEntry entry)
    {
        public DocumentEntry Entry { get; } = entry;

        public string Title => Entry.Title;

        public string Sub => Entry.FileName + (Entry.IsLatest ? "" : "(旧版)") + (Entry.IsFavorite ? " ・ お気に入り" : "");

        public string LastViewed => Entry.LastViewedAt?.ToLocalTime().ToString("yyyy/MM/dd HH:mm") ?? "";

        public string ViewCount => $"{Entry.ViewCount:N0} 回";
    }
}
