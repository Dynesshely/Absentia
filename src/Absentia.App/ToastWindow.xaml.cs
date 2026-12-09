using System.Windows;

namespace Absentia.App;

public partial class ToastWindow : Window
{
    public ToastWindow(string title, string body)
    {
        InitializeComponent();
        TitleText.Text = title;
        BodyText.Text = body;
        Opacity = 0;
    }

    public System.Windows.Media.Animation.Storyboard FadeIn()
    {
        var anim = new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150));
        BeginAnimation(OpacityProperty, anim);
        var sb = new System.Windows.Media.Animation.Storyboard();
        return sb;
    }

    public void FadeOutAndClose()
    {
        var anim = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200));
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
