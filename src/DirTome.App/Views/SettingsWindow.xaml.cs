using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using DirTome.App.ViewModels;

namespace DirTome.App.Views;

public partial class SettingsWindow : Window
{
    private bool _discard;

    public SettingsWindow()
    {
        InitializeComponent();
        // 位置由 CenterOwner 處理，這裡只避免視窗比工作區大。
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is SettingsViewModel old) old.PropertyChanged -= ModelChanged;
            if (e.NewValue is SettingsViewModel model) model.PropertyChanged += ModelChanged;
        };
    }

    private SettingsViewModel? Model => DataContext as SettingsViewModel;

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not SettingsViewModel model) return;
        // 儲存或清除後 ApiKeyInput 會變成空白，密碼框也要跟著清空。
        if (e.PropertyName == nameof(SettingsViewModel.ApiKeyInput) && model.ApiKeyInput.Length == 0 && KeyBox.SecurePassword.Length > 0)
            KeyBox.Clear();
        if (!model.HasUnsavedChanges) AskBeforeClosing(false);
    }

    private void KeyChanged(object sender, RoutedEventArgs e)
    {
        if (Model is { } model) model.ApiKeyInput = KeyBox.Password;
    }

    private void AskBeforeClosing(bool ask)
    {
        ConfirmBar.Visibility = ask ? Visibility.Visible : Visibility.Collapsed;
        ActionBar.Visibility = ask ? Visibility.Collapsed : Visibility.Visible;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _discard || Model is not { HasUnsavedChanges: true }) return;
        e.Cancel = true;
        AskBeforeClosing(true);
        UpdateLayout();
        SaveAndCloseButton.Focus();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (Model is { } model)
        {
            model.PropertyChanged -= ModelChanged;
            model.CancelPending();
        }
        base.OnClosed(e);
    }

    // 下拉選單展開時，Esc 會先被它用來收合，不會傳到這裡。
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;
        e.Handled = true;
        if (ConfirmBar.IsVisible) AskBeforeClosing(false);
        else Close();
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void StayClick(object sender, RoutedEventArgs e) => AskBeforeClosing(false);

    private void DiscardClick(object sender, RoutedEventArgs e)
    {
        _discard = true;
        Close();
    }

    private async void SaveAndCloseClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        await model.SaveCommand.ExecuteAsync();
        // 沒存成功就留在視窗，讓底部狀態列說明原因。
        if (model.HasUnsavedChanges) AskBeforeClosing(false);
        else Close();
    }
}
