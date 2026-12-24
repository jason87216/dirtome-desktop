using DirTome.Core.Ai;
using DirTome.Core.Settings;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DirTome.App.Services;
using DirTome.App.ViewModels;
using DirTome.App.Views;
using DirTome.Core.Probe;
using DirTome.Core.Rules;
using DirTome.Core.Services;
using DirTome.Core.Storage;
using DirTome.Core.Win32;

namespace DirTome.App;

public partial class MainWindow : Window
{
    private bool _closing;
    private bool _flushed;
    private bool _returnToList;
    private bool _pathFieldPressed;
    private bool _openingPath;
    private bool _pathFailed;

    private static readonly DependencyProperty IsEditingPathProperty =
        DependencyProperty.Register(nameof(IsEditingPath), typeof(bool), typeof(MainWindow));

    /// <summary>路徑列目前是輸入框（true）還是可點的路徑（false）。</summary>
    public bool IsEditingPath
    {
        get => (bool)GetValue(IsEditingPathProperty);
        private set => SetValue(IsEditingPathProperty, value);
    }

    public MainWindow()
    {
        InitializeComponent();
        // 小螢幕或高縮放比例時，不讓視窗超出工作區。
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
        DataContextChanged += ModelChanged;
        Loaded += InitializeAsync;
    }

    private async void InitializeAsync(object sender, RoutedEventArgs args)
    {
        Loaded -= InitializeAsync;
        try
        {
            var store = new JsonSettingsStore();
            var (folders, notes, browser, settings, bundle) = await Task.Run(() =>
            {
                var roots = new KnownFoldersResolver().Resolve();
                var repository = new SqliteNoteRepository();
                var options = store.Load();
                var rules = RuleBundleLoader.LoadDefaultWithInfo(options.CustomRulesFilePath);
                var service = new FolderBrowserService(repository, roots, rules.Rules,
                    LocalProbeService.FromWindowsRegistry(roots), repository);
                return (roots, repository, service, options, rules);
            });
            if (!IsLoaded) return;
            var model = new MainViewModel(browser, notes, new PlatformShellService(), folders,
                store, new WindowsCredentialStore(), notes, new HttpAiExplanationClient(), bundle, settings);
            DataContext = model;
            await model.InitializeAsync();
        }
        catch (Exception ex)
        {
            LoadingText.Text = (string)FindResource("App.LoadFailed");
            MessageBox.Show(this, UserErrorFormatter.Format(ex), (string)FindResource("App.LoadFailedTitle"));
        }
    }

    private MainViewModel? Model => DataContext as MainViewModel;

    private void ModelChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MainViewModel old)
        {
            old.BatchAiRequested -= ShowBatchAi;
            old.RecycleRequested -= ShowRecycleConfirm;
        }
        if (e.NewValue is not MainViewModel model) return;
        model.BatchAiRequested += ShowBatchAi;
        model.RecycleRequested += ShowRecycleConfirm;
        model.SettingsRequested += (_, _) =>
            new SettingsWindow { Owner = this, DataContext = model.CreateSettingsViewModel() }.ShowDialog();
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.SelectedEntry))
                Dispatcher.BeginInvoke(DispatcherPriority.Normal, Details.EntryChanged);
            else if (args.PropertyName == nameof(MainViewModel.IsBusy) && !model.IsBusy && _returnToList)
            {
                _returnToList = false;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusList);
            }
        };
    }

    private void ShowBatchAi(object? sender, BatchAiViewModel vm) =>
        new BatchAiDialog { Owner = this, DataContext = vm }.ShowDialog();

    private void ShowRecycleConfirm(object? sender, RecycleConfirmViewModel vm) =>
        new RecycleConfirmDialog { Owner = this, DataContext = vm }.ShowDialog();

    /// <summary>視窗變窄時先縮右欄、再縮左欄，保住中間清單的最小寬度。</summary>
    private void FitColumns(object sender, SizeChangedEventArgs e)
    {
        var excess = NavColumn.ActualWidth + InspectorColumn.ActualWidth + ListColumn.MinWidth + 10 - Shell.ActualWidth;
        foreach (var column in new[] { InspectorColumn, NavColumn })
        {
            if (excess <= 0) return;
            var width = Math.Max(column.MinWidth, column.ActualWidth - excess);
            excess -= column.ActualWidth - width;
            column.Width = new GridLength(width);
        }
    }

    private void BreadcrumbsChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange != 0 && sender is ScrollViewer viewer) viewer.ScrollToEnd();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!e.Handled && Model is { } model) e.Handled = HandleShortcut(model, e);
    }

    // 輸入法組字中的按鍵是 Key.ImeProcessed，不會誤觸這裡的快捷鍵。
    private bool HandleShortcut(MainViewModel model, KeyEventArgs e)
    {
        var inList = EntryList.IsKeyboardFocusWithin;
        var inPath = PathEditor.IsKeyboardFocusWithin;
        switch (e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers)
        {
            case (Key.F, ModifierKeys.Control):
                SearchBox.Focus();
                SearchBox.SelectAll();
                return true;
            case (Key.L, ModifierKeys.Control):
            case (Key.D, ModifierKeys.Alt):
                EditPath();
                return true;
            case (Key.Enter, ModifierKeys.None) when PathInputBox.IsKeyboardFocused:
                OpenTypedPath();
                return true;
            case (Key.Escape, ModifierKeys.None) when inPath:
                CancelPathEdit(model);
                return true;
            // 編輯路徑時，其餘按鍵都留給輸入框。
            case var _ when inPath:
                return false;
            case (Key.E, ModifierKeys.Control):
                if (model.OpenInExplorerCommand.CanExecute(null)) model.OpenInExplorerCommand.Execute(null);
                return true;
            case (Key.OemComma, ModifierKeys.Control):
                model.OpenSettingsCommand.Execute(null);
                return true;
            case (Key.F2, ModifierKeys.None):
                WriteNote(model.SelectedEntry ?? model.Entries.FirstOrDefault());
                return true;
            case (Key.F5, ModifierKeys.None):
                RunThenReturn(model.RefreshCommand, inList || Details.IsEditing);
                return true;
            case (Key.Up, ModifierKeys.Alt):
                RunThenReturn(model.UpCommand, inList || Details.IsEditing);
                return true;
            case (Key.Back, ModifierKeys.None) when inList:
                RunThenReturn(model.UpCommand, true);
                return true;
            case (Key.Enter, ModifierKeys.None) when inList:
                RunThenReturn(model.EnterCommand, true);
                return true;
            case (Key.Enter, ModifierKeys.Control) when Details.IsNoteFocused:
                SaveAndNext(model);
                return true;
            case (Key.Escape, ModifierKeys.None) when Details.IsEditing:
                if (model.SaveCommand.CanExecute(null)) model.SaveCommand.Execute(null);
                FocusList();
                return true;
            case (Key.Escape, ModifierKeys.None) when SearchBox.IsKeyboardFocused:
                if (model.SearchText.Length > 0) model.SearchText = "";
                else FocusList();
                return true;
            default:
                return false;
        }
    }

    private void EditPath()
    {
        if (Model is not { } model) return;
        if (!IsEditingPath)
        {
            _pathFailed = false;
            PathInputBox.Text = model.CurrentPath?.Replace('/', '\\') ?? "";
            IsEditingPath = true;
        }
        PathInputBox.Focus();
        PathInputBox.SelectAll();
    }

    private async void OpenTypedPath()
    {
        if (_openingPath || Model is not { } model) return;
        _openingPath = true;
        try
        {
            // 備註沒存成功時會留在原位，這時也要保留剛貼上的路徑。
            var opened = await model.NavigateInputAsync(PathInputBox.Text) && !model.Inspector.HasPendingChanges;
            _pathFailed = !opened;
            // 等待期間使用者已離開輸入框，就不搶回焦點。
            if (!IsEditingPath) return;
            if (opened)
            {
                IsEditingPath = false;
                FocusList();
            }
            else PathInputBox.Focus();
        }
        finally
        {
            _openingPath = false;
        }
    }

    private void CancelPathEdit(MainViewModel model)
    {
        IsEditingPath = false;
        if (_pathFailed)
        {
            _pathFailed = false;
            model.ClearError();
        }
        _returnToList = model.IsBusy;
        FocusList();
    }

    private void EditPathClick(object sender, RoutedEventArgs e) => EditPath();

    private void GoPathClick(object sender, RoutedEventArgs e) => OpenTypedPath();

    // 按下和放開都在空白處才算，連點某一層時不會誤開輸入框。
    private void PathFieldPressed(object sender, MouseButtonEventArgs e) => _pathFieldPressed = e.ClickCount == 1;

    private void PathFieldReleased(object sender, MouseButtonEventArgs e)
    {
        if (_pathFieldPressed) EditPath();
        _pathFieldPressed = false;
    }

    private void PathFocusLost(object sender, KeyboardFocusChangedEventArgs e)
    {
        // 切到別的視窗複製路徑（null）或用右鍵選單貼上時，保留輸入框。
        if (e.NewFocus is null or System.Windows.Controls.ContextMenu or MenuItem) return;
        if (e.NewFocus is Visual target && PathEditor.IsAncestorOf(target)) return;
        // 滑鼠還按著時先不換版面，等放開再收，才不會讓點擊落空。
        if (Mouse.LeftButton != MouseButtonState.Pressed) IsEditingPath = false;
    }

    protected override void OnPreviewMouseUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseUp(e);
        if (IsEditingPath && !PathEditor.IsMouseOver)
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => IsEditingPath = false);
    }

    /// <summary>換頁後清單列會重建，載入完成再把鍵盤焦點放回清單。</summary>
    private void RunThenReturn(ICommand command, bool returnToList)
    {
        if (!command.CanExecute(null)) return;
        _returnToList = returnToList;
        command.Execute(null);
    }

    private void FocusList()
    {
        if (Model is not { } model) return;
        model.SelectedEntry ??= model.Entries.FirstOrDefault();
        if (model.SelectedEntry is { } entry)
        {
            EntryList.ScrollIntoView(entry);
            EntryList.UpdateLayout();
            if (EntryList.ItemContainerGenerator.ContainerFromItem(entry) is ListBoxItem row && row.Focus()) return;
        }
        EntryList.Focus();
    }

    private void WriteNote(AtlasEntryViewModel? entry)
    {
        if (entry is null || Model is not { } model) return;
        model.SelectedEntry = entry;
        EntryList.ScrollIntoView(entry);
        Details.FocusNote();
    }

    private async void SaveAndNext(MainViewModel model)
    {
        var current = model.SelectedEntry;
        // 先記住下一項，備註視圖存檔後可能會移除目前這一列。
        var next = model.Entries.SkipWhile(entry => entry != current).Skip(1).FirstOrDefault();
        if (!await model.Inspector.FlushAsync() || next is null) return;
        if ((model.SelectedEntry == current || model.SelectedEntry is null) && model.Entries.Contains(next)) WriteNote(next);
    }

    private void WriteNoteClick(object sender, RoutedEventArgs e) =>
        WriteNote((sender as FrameworkElement)?.DataContext as AtlasEntryViewModel);

    private void RebindClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model || (sender as FrameworkElement)?.DataContext is not AtlasEntryViewModel entry) return;
        model.SelectedEntry = entry;
        model.RebindCommand.Execute(null);
    }

    private void ClearSearchClick(object sender, RoutedEventArgs e)
    {
        if (Model is { } model) model.SearchText = "";
        SearchBox.Focus();
    }

    private void EntryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source || IsInsideButton(source)
            || Model is not { } model || ItemsControl.ContainerFromElement(EntryList, source) is null) return;
        RunThenReturn(model.EnterCommand, true);
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        for (; source is not null and not ListBoxItem;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source))
            if (source is ButtonBase) return true;
        return false;
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _flushed || DataContext is not MainViewModel vm || !(vm.Inspector.HasPendingChanges || vm.Inspector.IsAiBusy)) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        IsEnabled = false;
        vm.Inspector.Lock(true);
        await Task.Yield();
        _flushed = await vm.Inspector.FlushAsync();
        _closing = false;
        vm.Inspector.Lock(false);
        IsEnabled = true;
        if (_flushed) Close();
        else MessageBox.Show(this, vm.Inspector.SaveStatus, (string)FindResource("App.UnsavedTitle"));
    }
}
