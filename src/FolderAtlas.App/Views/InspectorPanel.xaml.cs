using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FolderAtlas.App.ViewModels;

namespace FolderAtlas.App.Views;

public partial class InspectorPanel : UserControl
{
    public InspectorPanel()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is InspectorViewModel old) old.PropertyChanged -= AiChanged;
            if (e.NewValue is InspectorViewModel model) model.PropertyChanged += AiChanged;
        };
    }

    public bool IsNoteFocused => NoteBox.IsKeyboardFocused;
    public bool IsEditing => NoteBox.IsKeyboardFocused || NewTagBox.IsKeyboardFocused;

    public void FocusNote()
    {
        if (DataContext is not InspectorViewModel { HasSelection: true } inspector) return;
        inspector.IsNoteExpanded = true;
        // 等備註框展開並排好版面，才能捲到位置並取得焦點。
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            // 先讓整張備註卡露出來，卡片比畫面高時再確保輸入框看得到。
            NoteCard.BringIntoView();
            Scroller.UpdateLayout();
            NoteBox.BringIntoView();
            NoteBox.Focus();
            NoteBox.CaretIndex = NoteBox.Text.Length;
        });
    }

    /// <summary>換到另一個項目：捲回頂端，並清掉復原紀錄，避免 Ctrl+Z 把上一個項目的內容帶進來。</summary>
    public void EntryChanged()
    {
        Scroller.ScrollToTop();
        PasteFold.IsExpanded = false;
        foreach (var box in new[] { NoteBox, PromptBox, PasteBox })
        {
            box.IsUndoEnabled = false;
            box.IsUndoEnabled = true;
        }
    }

    /// <summary>面板展開、有新回答或有提示時，捲到使用者看得到的地方。換項目時屬性名稱為空字串，不會觸發。</summary>
    private void AiChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not InspectorViewModel model) return;
        switch (e.PropertyName)
        {
            case nameof(InspectorViewModel.IsAiPanelOpen) when model.IsAiPanelOpen:
                Reveal(AiPanel, DispatcherPriority.Loaded);
                break;
            case nameof(InspectorViewModel.AiErrorMessage) when model.AiErrorMessage != null:
            case nameof(InspectorViewModel.AiStatusMessage) when model.AiStatusMessage != null:
                Reveal(AiMessages, DispatcherPriority.Loaded);
                break;
            // 新回答排在最後捲動，讓畫面停在回答，而不是「已儲存」的提示。
            case nameof(InspectorViewModel.AiRecord) when model.HasAiRecord:
                Reveal(AiRecordCard, DispatcherPriority.Background);
                break;
        }
    }

    private void Reveal(FrameworkElement element, DispatcherPriority priority) =>
        Dispatcher.BeginInvoke(priority, () => element.BringIntoView());

    private void ExpandNoteClick(object sender, RoutedEventArgs e) => FocusNote();
}
