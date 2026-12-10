using System.Windows;
using Absentia.App.Chrome;
using Absentia.App.ViewModels;

namespace Absentia.App;

/// <summary>录入向导：DataContext 装配 + 窗口生命周期，抓帧/采集逻辑在 <see cref="EnrollViewModel"/> 与摄像头服务里。</summary>
public partial class EnrollWizard : ChromeWindow
{
    private readonly EnrollViewModel _viewModel;

    public EnrollWizard(EnrollViewModel viewModel)
    {
        InitializeComponent();

        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.CloseRequested += (_, _) => Close();

        Loaded += (_, _) => viewModel.Start();
        Closed += (_, _) => viewModel.Dispose();
    }
}
