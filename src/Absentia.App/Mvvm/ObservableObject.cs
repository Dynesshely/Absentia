using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Absentia.App.Mvvm;

/// <summary>
/// ViewModel 基类：<see cref="INotifyPropertyChanged"/> 的最小实现。
/// 全部自建，不引入第三方 MVVM 包。
/// </summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}
