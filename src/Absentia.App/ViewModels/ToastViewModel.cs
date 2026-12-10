using Absentia.App.Mvvm;

namespace Absentia.App.ViewModels;

/// <summary>右下角气泡（ToastWindow）的文案。</summary>
public sealed class ToastViewModel : ObservableObject
{
    private string _title;
    private string _body;

    public ToastViewModel(string title, string body)
    {
        _title = title;
        _body = body;
    }

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    public string Body
    {
        get => _body;
        set => SetProperty(ref _body, value);
    }
}
