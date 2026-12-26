using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PdfManager.App.Services;
using PdfManager.App.ViewModels;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace PdfManager.App;

// SC-25 お気に入り(決定ログ LA-2・LA-3)。お気に入りの PDF だけを、専用のタグで選別する。メイン画面を操作できる状態で開く
public partial class FavoritesWindow : FluentWindow
{
    private readonly FavoritesViewModel _viewModel;
    private readonly Action<IReadOnlyList<(string Id, string Title, string FileName)>> _open;
    private bool _restoring;

    public FavoritesWindow(MainViewModel main, Action<IReadOnlyList<(string Id, string Title, string FileName)>> open)
    {
        InitializeComponent();
        WindowPlacement.KeepOnScreen(this);
        SystemThemeWatcher.Watch(this);
        _open = open;
        _viewModel = new FavoritesViewModel(main, new WpfUiDialogs(this));
        _viewModel.SelectionRestoreRequested += RestoreSelection;
        DataContext = _viewModel;
        // メイン画面で ♡ を付け外ししたり、登録・編集したりしたら読み直す
        main.FavoritesChanged += _viewModel.Reload;
        Closed += (_, _) => main.FavoritesChanged -= _viewModel.Reload;
    }

    private void RestoreSelection(IReadOnlyCollection<string> ids)
    {
        _restoring = true;
        CardList.SelectedItems.Clear();
        foreach (var card in _viewModel.Results.Where(c => ids.Contains(c.Id)))
        {
            CardList.SelectedItems.Add(card);
        }
        _restoring = false;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 一覧を作り直している間の選択の変化は、利用者の操作ではない
        if (!_restoring && ReferenceEquals(CardList.ItemsSource, _viewModel.Results))
        {
            _viewModel.Selected = CardList.SelectedItems.Cast<FavoriteCard>().Where(c => _viewModel.Results.Contains(c)).ToList();
        }
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => OpenSelected();

    private void OnCardDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(CardList, source) is not null)
        {
            OpenSelected();
        }
    }

    private void OnCardKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OpenSelected();
        }
    }

    private void OpenSelected()
    {
        if (_viewModel.Selected.Count > 0)
        {
            _open(_viewModel.Selected.Select(c => (c.Id, c.Title, c.Card.FileName)).ToList());
        }
    }

    private void OnNewTagKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _viewModel.AddTagCommand.Execute(null);
        }
    }

    // 決定ログ LA-8: タグの右の「…」から、名前の変更・削除
    private void OnTagMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FavoriteTagFilter { Name: { } name } } button)
        {
            var rename = new System.Windows.Controls.MenuItem { Header = "名前の変更" };
            rename.Click += async (_, _) => await _viewModel.RenameTagAsync(name);
            var delete = new System.Windows.Controls.MenuItem { Header = "削除" };
            delete.Click += async (_, _) => await _viewModel.DeleteTagAsync(name);
            var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            menu.Items.Add(rename);
            menu.Items.Add(delete);
            menu.IsOpen = true;
        }
    }
}
