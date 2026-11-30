using System.ComponentModel;
using System.IO;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PdfManager.App.Services;
using PdfManager.App.ViewModels;
using PdfManager.Core.Database;
using PdfManager.Core.Export;
using PdfManager.Core.Library;
using PdfManager.Core.Storage;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace PdfManager.App;

public partial class ManageWindow : FluentWindow
{
    private readonly ManageViewModel _viewModel;
    private bool _closeConfirmed;

    private readonly DataFolder _dataFolder;
    private readonly LibraryInfo? _library;

    // libraries:配下のタグの欄を畳んだかを PC ごとに覚える(決定ログ HC-7)。null なら覚えない。
    // library:タグ設定の書き出し・取り込みに使う(決定ログ IB-4)。null ならボタンを使えない
    public ManageWindow(DataFolder dataFolder, Func<string?, bool>? isStorageAvailable = null, LibraryActions? libraries = null, LibraryInfo? library = null)
    {
        InitializeComponent();
        _dataFolder = dataFolder;
        _library = library;
        WindowPlacement.KeepOnScreen(this);
        _viewModel = new ManageViewModel(dataFolder, new WpfUiDialogs(this), isStorageAvailable,
            childPanelExpanded: !(libraries?.ChildTagsCollapsed ?? false),
            saveChildPanelExpanded: libraries is null ? null : expanded => libraries.SetChildTagsCollapsed(!expanded));
        DataContext = _viewModel;
        SystemThemeWatcher.Watch(this);
        Closing += OnClosing;
    }

    // 決定ログ HC-8: 保存していないタグ名・別名があれば聞く。閉じる途中の処理の中では閉じ直せないため、終わってから確認する(R-8)
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closeConfirmed || !_viewModel.HasUnsavedTagEdits)
        {
            return;
        }
        e.Cancel = true;
        Dispatcher.BeginInvoke(async () =>
        {
            if (await _viewModel.ConfirmCloseAsync())
            {
                _closeConfirmed = true;
                Close();
            }
        });
    }

    // 決定ログ HC-6: 配下のタグをダブルクリックすると、そのタグを開く
    private void OnChildTagDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: ChildTagRow row })
        {
            _viewModel.OpenChildTag(row);
        }
    }

    // ==== タグ設定の書き出し・取り込み(決定ログ IB-1〜IB-5) ====

    private async void OnExportSettingsClick(object sender, RoutedEventArgs e)
    {
        var dialogs = new WpfUiDialogs(this);
        if (_library is null)
        {
            return;
        }
        var now = DateTimeOffset.Now;
        var dialog = new SaveFileDialog
        {
            Title = "タグ設定の書き出し先(USB メモリなど)",
            FileName = TagSettings.FileName(_library, now),
            Filter = "タグ設定 (*.json)|*.json",
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }
        try
        {
            TagSettingsFile file;
            using (var connection = PdfManagerDatabase.Open(_dataFolder.DatabasePath))
            {
                file = TagSettings.Build(connection, _library, now);
            }
            File.WriteAllBytes(dialog.FileName, TagSettings.Serialize(file));
            await dialogs.ShowErrorAsync(
                $"タグ設定を書き出しました(タググループ {file.Groups.Count} 件・タグ {file.Tags.Count} 件・補助項目 {file.Fields.Count} 件・タブ {file.Tabs.Count} 件)。\n{dialog.FileName}\n\nほかの PC やライブラリの「項目・タグ」で「タグ設定を取り込む」を押して、このファイルを選ぶと取り込めます。",
                "タグ設定を書き出す");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await dialogs.ShowErrorAsync($"書き出せませんでした。\n\n{ex.Message}", "タグ設定を書き出す");
        }
    }

    private async void OnImportSettingsClick(object sender, RoutedEventArgs e)
    {
        var dialogs = new WpfUiDialogs(this);
        if (_library is null)
        {
            return;
        }
        var dialog = new OpenFileDialog { Title = "取り込むタグ設定のファイルを選択", Filter = "タグ設定 (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }
        TagSettingsFile file;
        TagSettingsPlan plan;
        try
        {
            file = TagSettings.Deserialize(File.ReadAllText(dialog.FileName));
            using var connection = PdfManagerDatabase.Open(_dataFolder.DatabasePath);
            plan = TagSettings.Plan(connection, file, _library);
        }
        catch (Exception ex) when (ex is LibraryException or IOException or UnauthorizedAccessException)
        {
            await dialogs.ShowErrorAsync(ex.Message, "タグ設定を取り込む");
            return;
        }
        // 決定ログ IB-3・IB-5: 足すものと、今のままにする違いを見せてから取り込む
        var differences = plan.Differences.Count == 0 ? ""
            : $"\n\n次の {plan.Differences.Count} 件はこのライブラリと違いますが、今のままにします。\n・" + string.Join("\n・", plan.Differences.Take(8))
              + (plan.Differences.Count > 8 ? $"\nほか {plan.Differences.Count - 8} 件" : "");
        var other = plan.IsOtherLibrary ? $"\n\n※ 別のライブラリ「{plan.SourceLibraryName}」から書き出したファイルです。" : "";
        if (plan.NewTotal == 0)
        {
            await dialogs.ShowErrorAsync($"このライブラリにないものはありませんでした(足すものはありません)。{differences}{other}", "タグ設定を取り込む");
            return;
        }
        if (!await dialogs.ConfirmAsync("タグ設定を取り込む",
                $"次のものをこのライブラリに足します(消したり、名前を変えたりはしません)。\n{plan.Summary}{differences}{other}", "取り込む"))
        {
            return;
        }
        TagSettingsResult result;
        using (var connection = PdfManagerDatabase.Open(_dataFolder.DatabasePath))
        {
            result = TagSettings.Apply(connection, file, _library);
        }
        _viewModel.Reload();
        await dialogs.ShowErrorAsync($"取り込みました:{result.Plan.Summary}"
            + (result.Skipped.Count == 0 ? "" : $"\n\n次の {result.Skipped.Count} 件は足せませんでした。\n・" + string.Join("\n・", result.Skipped.Take(8))),
            "タグ設定を取り込む");
    }

    // 決定ログ HC-4: 追加したあとも入力欄にカーソルを残す
    private void OnAddChildClick(object sender, RoutedEventArgs e) => Dispatcher.BeginInvoke(() => ChildTagNameBox.Focus());
}
