using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using System.ComponentModel;

namespace DeskBox.ViewModels;

// Templates share one low-frequency presentation source. Binding all of
// their labels, icons and margins to the whole widget VM otherwise fans
// out every search, count and selection event to each realized binding.

public sealed partial class TodoWidgetViewModel
{
    private TodoListPresentation? _listPresentation;
    public TodoListPresentation ListPresentation => _listPresentation ??= new(this);
}

[WinRT.GeneratedBindableCustomProperty]
public sealed partial class TodoListPresentation : ObservableObject
{
    private readonly TodoWidgetViewModel _owner;
    private bool _usesSnapshot;

    internal TodoListPresentation(TodoWidgetViewModel owner)
    {
        _owner = owner;
        owner.PropertyChanged += ForwardPresentationChange;
    }

    public object PresentedRows => _owner.PresentedRows;

    public object[] VisibleItemsSource
    {
        get
        {
            _usesSnapshot = true;
            return _owner.VisibleItemsSource;
        }
    }

    public double SmallIconSize => _owner.SmallIconSize;
    public double SecondaryTextSize => _owner.SecondaryTextSize;
    public string DueDateText => _owner.DueDateText;
    public string CopyText => _owner.CopyText;
    public double TextSize => _owner.TextSize;
    public int ItemPreviewLineCount => _owner.ItemPreviewLineCount;
    public double ItemTextLineHeight => _owner.ItemTextLineHeight;

    private void ForwardPresentationChange(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or
            nameof(SmallIconSize) or
            nameof(SecondaryTextSize) or
            nameof(DueDateText) or
            nameof(CopyText) or
            nameof(TextSize) or
            nameof(ItemPreviewLineCount) or
            nameof(ItemTextLineHeight))
        {
            OnPropertyChanged(e);
        }
        else if (_usesSnapshot && e.PropertyName == nameof(VisibleItemsSource))
        {
            OnPropertyChanged(e);
        }
    }
}

public sealed partial class QuickCaptureWidgetViewModel
{
    private QuickCaptureListPresentation? _listPresentation;
    public QuickCaptureListPresentation ListPresentation => _listPresentation ??= new(this);
}

[WinRT.GeneratedBindableCustomProperty]
public sealed partial class QuickCaptureListPresentation : ObservableObject
{
    private readonly QuickCaptureWidgetViewModel _owner;
    private bool _usesSnapshot;

    internal QuickCaptureListPresentation(QuickCaptureWidgetViewModel owner)
    {
        _owner = owner;
        owner.PropertyChanged += ForwardPresentationChange;
    }

    public object PresentedRows => _owner.PresentedRows;

    public object[] VisibleItemsSource
    {
        get
        {
            _usesSnapshot = true;
            return _owner.VisibleItemsSource;
        }
    }

    public string DetailPopoutText => _owner.DetailPopoutText;
    public string DetailCopyText => _owner.DetailCopyText;
    public int ItemPreviewLineCount => _owner.ItemPreviewLineCount;
    public Visibility CreatedTimeVisibility => _owner.CreatedTimeVisibility;
    public Visibility ListVisibility => _owner.ListVisibility;

    private void ForwardPresentationChange(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or
            nameof(DetailPopoutText) or
            nameof(DetailCopyText) or
            nameof(ItemPreviewLineCount) or
            nameof(CreatedTimeVisibility) or
            nameof(ListVisibility))
        {
            OnPropertyChanged(e);
        }
        else if (_usesSnapshot && e.PropertyName == nameof(VisibleItemsSource))
        {
            OnPropertyChanged(e);
        }
    }
}
