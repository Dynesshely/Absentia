using System.Windows;
using System.Windows.Media.Animation;
using Absentia.App.ViewModels;

namespace Absentia.App;

/// <summary>右下角气泡：文案来自 <see cref="ToastViewModel"/>，这里只保留淡入淡出的动画。</summary>
public partial class ToastWindow : Window
{
    public ToastWindow(ToastViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Opacity = 0;
    }

    public Storyboard FadeIn()
    {
        var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150));
        BeginAnimation(OpacityProperty, anim);
        return new Storyboard();
    }

    public void FadeOutAndClose()
    {
        var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200));
        anim.Completed += (_, _) =>
        {
            try
            {
                Close();
            }
            catch
            {
            }
        };
        BeginAnimation(OpacityProperty, anim);
    }
}
