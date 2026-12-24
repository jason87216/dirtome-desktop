using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using DirTome.App.ViewModels;

namespace DirTome.App.Views;

public partial class BatchAiDialog : Window
{
    public BatchAiDialog()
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
            if (e.OldValue is BatchAiViewModel old) old.PropertyChanged -= ModelChanged;
            if (e.NewValue is BatchAiViewModel model) model.PropertyChanged += ModelChanged;
        };
        Loaded += (_, _) =>
        {
            if (DataContext is BatchAiViewModel { HasExported: false, IsBusy: false } model)
                model.ExportStructureCommand.Execute(null);
        };
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 預覽在最下面，出現時捲過去，使用者才會先看過再寫入。
        if (e.PropertyName == nameof(BatchAiViewModel.HasPreview) && sender is BatchAiViewModel { HasPreview: true })
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => PreviewArea.BringIntoView());
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is BatchAiViewModel model)
        {
            model.PropertyChanged -= ModelChanged;
            model.CancelPending();
        }
        base.OnClosed(e);
    }
}
