using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using DirTome.App.ViewModels;

namespace DirTome.App.Views;

public partial class RecycleConfirmDialog : Window
{
    public RecycleConfirmDialog()
    {
        InitializeComponent();
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        MaxHeight = area.Height;
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is RecycleConfirmViewModel old) old.PropertyChanged -= ModelChanged;
            if (e.NewValue is RecycleConfirmViewModel model) model.PropertyChanged += ModelChanged;
        };
        // 一開啟就停在「取消」，直接按 Enter 或空白鍵都不會移走東西。
        Loaded += (_, _) => CancelButton.Focus();
    }

    private RecycleConfirmViewModel? Model => DataContext as RecycleConfirmViewModel;

    /// <summary>依內容決定初始高度後就固定，之後出現錯誤提示時不會把按鈕推出畫面。</summary>
    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        SizeToContent = SizeToContent.Manual;
        MaxHeight = double.PositiveInfinity;
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Succeeded 會比 IsBusy 早變動，等整個流程（含操作紀錄）結束才關閉或交還焦點。
        if (e.PropertyName != nameof(RecycleConfirmViewModel.IsBusy) || sender is not RecycleConfirmViewModel { IsBusy: false } model) return;
        if (model.Succeeded) DialogResult = true;
        else Dispatcher.BeginInvoke(DispatcherPriority.Input, () => CancelButton.Focus());
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (Model is { IsBusy: true }) e.Cancel = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        if (Model is { } model) model.PropertyChanged -= ModelChanged;
        base.OnClosed(e);
    }
}
