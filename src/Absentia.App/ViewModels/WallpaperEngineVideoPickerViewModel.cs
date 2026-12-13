using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using Absentia.App.Mvvm;
using Absentia.Core;

namespace Absentia.App.ViewModels;

/// <summary>选择器网格里的一格：缩略图（WE 的 preview.gif / preview.jpg）+ 标题 + 「当前」标记。</summary>
public sealed class WallpaperEngineVideoItemViewModel
{
    public WallpaperEngineVideoItemViewModel(
        WallpaperEngineVideo video,
        ImageSource? thumbnail,
        bool isCurrent)
    {
        Video = video;
        Thumbnail = thumbnail;
        IsCurrent = isCurrent;
    }

    public WallpaperEngineVideo Video { get; }

    /// <summary>预览图（已解码并冻结，可跨线程）；没有预览图时为 null，界面上显示占位说明。</summary>
    public ImageSource? Thumbnail { get; }

    public bool HasThumbnail => Thumbnail is not null;

    public string Title => Video.Title;

    public string FileName => Video.FileName;

    public string WorkshopId => Video.WorkshopId;

    /// <summary>「当前」标记：这一格就是背景当前用着的那个视频。</summary>
    public bool IsCurrent { get; }

    /// <summary>
    /// 卡片上的尺寸 + 比例标注：「1920×1080 · 16:9」。
    /// <para>
    /// WE 的 preview 图是正方形缩略图，光看缩略图完全看不出壁纸是宽屏还是竖屏，
    /// 所以这里直接标视频真实像素与最简比例；读不到尺寸（webm / 文件损坏）时显示「尺寸未知」。
    /// </para>
    /// </summary>
    public string AspectText => Video.AspectText;

    /// <summary>鼠标悬停 / 卡片副标题：文件名 + workshop id，方便确认选的是哪一个。</summary>
    public string DetailText => $"{FileName} · workshop {WorkshopId}";
}

/// <summary>
/// 「选择 Wallpaper Engine 视频壁纸」对话框的 ViewModel。
/// <para>
/// 扫描逻辑全部在 <see cref="WallpaperEngineVideoScanner"/>（Core，可单测）；这里只负责
/// 「后台跑扫描 → 填列表 → 按标题过滤 → 记住选中」。弹窗本身是独立的 <c>WallpaperEngineVideoPickerWindow</c>，
/// code-behind 只做「确认 / 取消 / 双击」这三件事。
/// </para>
/// </summary>
public sealed class WallpaperEngineVideoPickerViewModel : ObservableObject
{
    /// <summary>空状态主文案（需求里指定的那句话，不随路径变化）。</summary>
    public const string EmptyTitleText = "没有找到 Wallpaper Engine 视频壁纸";

    private readonly List<WallpaperEngineVideoItemViewModel> _all = [];
    private readonly RelayCommand _refreshCommand;

    private string _searchText = string.Empty;
    private bool _isBusy;
    private string _statusText = string.Empty;
    private string _emptyDetail = string.Empty;
    private WallpaperEngineVideoItemViewModel? _selectedItem;

    /// <param name="currentVideoPath">背景当前用着的视频路径（用来预选 + 打「当前」标记）。</param>
    /// <param name="explicitPath">
    /// 手动指定的 WE 安装目录 / workshop 内容目录（null = 自动探测）。
    /// 本轮 UI 还没有「手动指定」入口，参数先留着，方便以后加设置项。
    /// </param>
    public WallpaperEngineVideoPickerViewModel(string? currentVideoPath = null, string? explicitPath = null)
    {
        CurrentVideoPath = string.IsNullOrWhiteSpace(currentVideoPath) ? null : currentVideoPath.Trim();
        ExplicitPath = explicitPath;

        _refreshCommand = new RelayCommand(() => _ = LoadAsync(), () => !IsBusy);
        RefreshCommand = _refreshCommand;
    }

    /// <summary>对话框里当前选中项的「视频」（取消 / 未选时为 null）。</summary>
    public WallpaperEngineVideo? SelectedVideo => _selectedItem?.Video;

    public string? CurrentVideoPath { get; }

    public string? ExplicitPath { get; }

    /// <summary>过滤后的列表（4 列网格直接绑它）。</summary>
    public ObservableCollection<WallpaperEngineVideoItemViewModel> Items { get; } = [];

    public RelayCommand RefreshCommand { get; }

    /// <summary>搜索框：按标题过滤，大小写不敏感。</summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? string.Empty))
                return;

            ApplyFilter();
        }
    }

    public WallpaperEngineVideoItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (!SetProperty(ref _selectedItem, value))
                return;

            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(SelectedVideo));
            OnPropertyChanged(nameof(SelectedDetailText));
        }
    }

    public bool HasSelection => _selectedItem is not null;

    /// <summary>「使用选中」按钮右边的说明行（带尺寸 / 比例，方便确认选的是不是宽屏那款）。</summary>
    public string SelectedDetailText => _selectedItem is null
        ? "未选择壁纸（双击缩略图也可以直接使用）"
        : $"已选：{_selectedItem.Title} · {_selectedItem.FileName} · {_selectedItem.AspectText}";

    /// <summary>扫描进行中（界面上盖一层「正在扫描…」）。</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value))
                return;

            _refreshCommand.RaiseCanExecuteChanged();
            NotifyViewState();
        }
    }

    /// <summary>顶部状态行：扫到几个、有没有预览图、从哪个目录扫的。</summary>
    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>空状态下的说明：找不到 WE 时给出检查过的路径，找到了但没视频壁纸时说明原因。</summary>
    public string EmptyDetail
    {
        get => _emptyDetail;
        private set => SetProperty(ref _emptyDetail, value);
    }

    public string EmptyTitle => EmptyTitleText;

    public bool ShowBusy => IsBusy;

    public bool ShowEmpty => !IsBusy && Items.Count == 0;

    public bool ShowList => !IsBusy && Items.Count > 0;

    /// <summary>后台扫描一次并填充列表（窗口 Loaded 时调用一次；「重新扫描」也走它）。</summary>
    public async Task LoadAsync()
    {
        if (IsBusy)
            return;

        IsBusy = true;
        StatusText = "正在扫描 Wallpaper Engine 壁纸目录…";
        EmptyDetail = string.Empty;

        try
        {
            var snapshot = await Task.Run(Scan);

            _all.Clear();
            _all.AddRange(snapshot.Items);

            StatusText = BuildStatus(snapshot.Location, snapshot.Items);
            EmptyDetail = BuildEmptyDetail(snapshot.Location, snapshot.Items);
        }
        catch (Exception ex)
        {
            // 扫描本身已经吞掉了各类坏数据；走到这里说明是意料之外的问题（例如找不到驱动盘）
            Log.Warn("扫描 Wallpaper Engine 视频壁纸失败：" + ex.Message);
            _all.Clear();
            StatusText = string.Empty;
            EmptyDetail = "扫描失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }

        ApplyFilter(preferCurrent: true);
        NotifyViewState();
    }

    // ---------------- 内部 ----------------

    private ScanSnapshot Scan()
    {
        var location = WallpaperEngineLocator.Resolve(ExplicitPath);
        var videos = WallpaperEngineVideoScanner.Scan(location);

        var items = new List<WallpaperEngineVideoItemViewModel>(videos.Count);
        foreach (var video in videos)
        {
            // 缩略图可能没有（preview 缺失），也可能解码失败（LoadImage 返回 null）
            var thumbnail = video.PreviewPath is null ? null : BackgroundVisuals.LoadImage(video.PreviewPath);
            var isCurrent = CurrentVideoPath is not null
                && string.Equals(video.VideoPath, CurrentVideoPath, StringComparison.OrdinalIgnoreCase);

            items.Add(new WallpaperEngineVideoItemViewModel(video, thumbnail, isCurrent));
        }

        return new ScanSnapshot(location, items);
    }

    /// <summary>按 <see cref="SearchText"/> 过滤；选中项被过滤掉时自动选第一个结果。</summary>
    /// <param name="preferCurrent">首次加载时把「当前用着的那个」选上。</param>
    private void ApplyFilter(bool preferCurrent = false)
    {
        var keyword = _searchText.Trim();
        var filtered = keyword.Length == 0
            ? _all
            : _all.Where(item => item.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();

        var previous = _selectedItem;

        Items.Clear();
        foreach (var item in filtered)
            Items.Add(item);

        WallpaperEngineVideoItemViewModel? next = null;

        if (previous is not null && filtered.Contains(previous))
        {
            next = previous;
        }
        else if (preferCurrent && CurrentVideoPath is not null)
        {
            next = filtered.FirstOrDefault(item => item.IsCurrent);
        }

        next ??= filtered.FirstOrDefault();

        // 直接写字段再统一通知：SelectedItem 的 setter 会额外抛 HasSelection / SelectedDetailText
        SelectedItem = next;

        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowList));
    }

    private void NotifyViewState()
    {
        OnPropertyChanged(nameof(ShowBusy));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowList));
        OnPropertyChanged(nameof(EmptyTitle));
    }

    private static string BuildStatus(WallpaperEngineLocation location, IReadOnlyList<WallpaperEngineVideoItemViewModel> items)
    {
        if (items.Count == 0)
            return string.Empty;

        var withPreview = items.Count(item => item.HasThumbnail);
        var suffix = location.WorkshopContentRoot is { Length: > 0 } root
            ? " · " + root
            : string.Empty;

        return $"共 {items.Count} 个视频壁纸（{withPreview} 个有预览图）{suffix}";
    }

    private static string BuildEmptyDetail(
        WallpaperEngineLocation location,
        IReadOnlyList<WallpaperEngineVideoItemViewModel> items)
    {
        if (items.Count > 0)
            return string.Empty;

        if (!location.Found)
        {
            var lines = new List<string> { location.Problem };

            if (location.SearchedDirectories.Count > 0)
            {
                lines.Add("检查过的位置：");
                lines.AddRange(location.SearchedDirectories
                    .Take(6)
                    .Select(directory => "· " + directory));
                if (location.SearchedDirectories.Count > 6)
                    lines.Add($"· …（共 {location.SearchedDirectories.Count} 个）");
            }

            lines.Add("确认 Wallpaper Engine 已在 Steam 里启动过一次；如果装在非默认目录，可以在下次扫描前把路径填进设置。");
            return string.Join(Environment.NewLine, lines);
        }

        if (location.WorkshopContentRoot is null)
            return location.Problem;

        return $"已扫描 {location.WorkshopContentRoot}，里面没有 type = \"video\" 的壁纸。{Environment.NewLine}"
            + "Scene 类型的壁纸由 Wallpaper Engine 自己的引擎渲染（shader + 3D 模型），外部无法复现，"
            + "所以只能在 workshop 里换一款视频类型的壁纸。";
    }

    private sealed record ScanSnapshot(
        WallpaperEngineLocation Location,
        IReadOnlyList<WallpaperEngineVideoItemViewModel> Items);
}
