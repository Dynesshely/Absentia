using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using Absentia.App.Localization;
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

    /// <summary>
    /// 来源标签：「WE 视频」（扫描 workshop 得到）或「预渲染（mpkg）」（用户手动导入的场景录像）。
    /// 卡片左上角用一枚小胶囊显示，让用户一眼看出这条是从包里解的。
    /// </summary>
    public string SourceLabel => Video.SourceLabel;

    /// <summary>是否来自 mpkg 导入（卡片描边 / 详情行用）。</summary>
    public bool IsPrerendered => Video.Source == WallpaperEngineVideoSource.PrerenderedMpkg;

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
    public string DetailText => IsPrerendered
        ? $"{FileName} · {SourceLabel}"
        : $"{FileName} · workshop {WorkshopId}";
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
    public static string EmptyTitleText => Loc.Get("wePicker.emptyTitle");

    /// <summary>扫描中的忙碌文案。</summary>
    public static string ScanBusyText => Loc.Get("wePicker.scanBusy");

    /// <summary>解包 mpkg 时的忙碌文案（文件几十 MB，写盘要几秒，必须让用户知道在动）。</summary>
    public static string ImportBusyText => Loc.Get("wePicker.importBusy");

    private readonly List<WallpaperEngineVideoItemViewModel> _all = [];
    private readonly RelayCommand _refreshCommand;
    private readonly string? _cacheRoot;

    private string _searchText = string.Empty;
    private bool _isBusy;
    private string _busyText = ScanBusyText;
    private string _statusText = string.Empty;
    private string _errorText = string.Empty;
    private string _emptyDetail = string.Empty;
    private WallpaperEngineVideoItemViewModel? _selectedItem;

    /// <param name="currentVideoPath">背景当前用着的视频路径（用来预选 + 打「当前」标记）。</param>
    /// <param name="explicitPath">
    /// 手动指定的 WE 安装目录 / workshop 内容目录（null = 自动探测）。
    /// 本轮 UI 还没有「手动指定」入口，参数先留着，方便以后加设置项。
    /// </param>
    /// <param name="weVideoCacheRoot">
    /// mpkg 解包缓存的根（null = <see cref="WeVideoCache.DefaultRoot"/>，即
    /// <c>%ProgramData%\Absentia\we-video-cache</c>）；单测 / 排查时可以指到别的目录。
    /// </param>
    public WallpaperEngineVideoPickerViewModel(
        string? currentVideoPath = null,
        string? explicitPath = null,
        string? weVideoCacheRoot = null)
    {
        CurrentVideoPath = string.IsNullOrWhiteSpace(currentVideoPath) ? null : currentVideoPath.Trim();
        ExplicitPath = explicitPath;
        _cacheRoot = string.IsNullOrWhiteSpace(weVideoCacheRoot) ? null : weVideoCacheRoot.Trim();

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
        ? Loc.Get("wePicker.noSelection")
        : Loc.Format("wePicker.selectedFormat", _selectedItem.Title, _selectedItem.SourceLabel, _selectedItem.FileName, _selectedItem.AspectText);

    /// <summary>扫描进行中（界面上盖一层「正在扫描…」）。</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value))
                return;

            _refreshCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(IsImportEnabled));
            NotifyViewState();
        }
    }

    /// <summary>忙碌区那句话：扫描时说「正在扫描…」，导入时说到第几 %。</summary>
    public string BusyText
    {
        get => _busyText;
        private set => SetProperty(ref _busyText, value);
    }

    /// <summary>
    /// 导入失败的原因（红色显示在顶部）。成功时清空；文案直接来自 Core 的
    /// <see cref="WallpaperEngineMpkgImporter"/>（例如「这个 mpkg 里没有 wallpaper.mp4」）。
    /// </summary>
    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (!SetProperty(ref _errorText, value ?? string.Empty))
                return;

            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => _errorText.Length > 0;

    /// <summary>忙碌时禁用「从 .mpkg 导入…」（同一时刻只做一件事）。</summary>
    public bool IsImportEnabled => !IsBusy;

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
        BusyText = ScanBusyText;
        ErrorText = string.Empty;
        StatusText = ScanBusyText;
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
            EmptyDetail = Loc.Get("wePicker.scanFailedPrefix") + ex.Message;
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

        // workshop 里的视频壁纸 + 之前导入过的 mpkg（缓存里的），按视频路径去重
        var videos = WallpaperEngineVideoScanner.Scan(location)
            .Concat(WallpaperEngineMpkgImporter.ScanCache(_cacheRoot))
            .GroupBy(video => video.VideoPath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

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

    /// <summary>
    /// 导入一个用户手动导出的 WE <c>.mpkg</c>（场景壁纸的预渲染视频）：
    /// 后台解析 + 解包到缓存（命中缓存则跳过）→ 加入列表 → 自动选中。
    /// <para>
    /// 失败不抛异常：返回的 <see cref="MpkgImportResult"/> 带一句给人看的原因，同时写进
    /// <see cref="ErrorText"/>（对话框顶部红字），所以「这个 mpkg 里没有 wallpaper.mp4」这类
    /// 提示用户一定看得到。
    /// </para>
    /// </summary>
    /// <param name="mpkgPath">用户选中的 mpkg 路径。</param>
    public async Task<MpkgImportResult> ImportAsync(string? mpkgPath)
    {
        if (string.IsNullOrWhiteSpace(mpkgPath))
            return MpkgImportResult.Fail(Loc.Get("wePicker.noMpkgSelected"));

        if (IsBusy)
            return MpkgImportResult.Fail(Loc.Get("wePicker.busyRetry"));

        ErrorText = string.Empty;
        IsBusy = true;
        BusyText = ImportBusyText;
        StatusText = Loc.Format("wePicker.importingFormat", Path.GetFileName(mpkgPath));

        ImportOutcome outcome;
        try
        {
            var progress = new Progress<double>(value =>
            {
                // 解包在后台线程跑，进度经 SynchronizationContext 回到 UI 线程；
                // 收尾之后迟到的回调不要再改文案（否则会残留一个「99%」）
                if (IsBusy)
                    BusyText = Loc.Format("wePicker.unpackProgressFormat", value * 100);
            });

            outcome = await Task.Run(() => ImportOnWorker(mpkgPath, progress));
        }
        catch (Exception ex)
        {
            Log.Warn("从 mpkg 导入视频失败：" + ex.Message);
            outcome = new ImportOutcome(MpkgImportResult.Fail(Loc.Get("wePicker.importFailedPrefix") + ex.Message), null);
        }
        finally
        {
            IsBusy = false;
            BusyText = ScanBusyText;
        }

        if (!outcome.Result.Success || outcome.Item is null)
        {
            ErrorText = outcome.Result.Error;
            StatusText = Loc.Get("wePicker.importFailed");
            return outcome.Result;
        }

        // 重复导入同一个包时复用已有卡片（视频路径相同），不堆重复格子
        var existing = _all.FirstOrDefault(item =>
            string.Equals(item.Video.VideoPath, outcome.Item.Video.VideoPath, StringComparison.OrdinalIgnoreCase));
        var target = existing ?? outcome.Item;
        if (existing is null)
            _all.Insert(0, outcome.Item);

        // 搜索框可能正好把这个包过滤掉：先清空，保证导入后一定看得见、并且被自动选中
        if (!MatchesFilter(target))
            SearchText = string.Empty;

        ApplyFilter();
        SelectedItem = Items.FirstOrDefault(item => ReferenceEquals(item, target)) ?? target;

        StatusText = outcome.Result.FromCache
            ? Loc.Format("wePicker.importedFromCacheFormat", target.Title, target.FileName)
            : Loc.Format("wePicker.importedFormat", target.Title, target.FileName);

        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowList));
        return outcome.Result;
    }

    /// <summary>
    /// 后台线程上的导入：Core 负责解析 / 解包 / 读标题，这里只把缩略图解码成可跨线程的 BitmapSource。
    /// 完全不抛异常（<see cref="WallpaperEngineMpkgImporter.Import"/> 自己收敛了所有失败）。
    /// </summary>
    private ImportOutcome ImportOnWorker(string mpkgPath, IProgress<double> progress)
    {
        var result = WallpaperEngineMpkgImporter.Import(mpkgPath, _cacheRoot, progress);
        if (!result.Success || result.Video is null)
            return new ImportOutcome(result, null);

        var thumbnail = result.Video.PreviewPath is null
            ? null
            : BackgroundVisuals.LoadImage(result.Video.PreviewPath);

        var isCurrent = CurrentVideoPath is not null
            && string.Equals(result.Video.VideoPath, CurrentVideoPath, StringComparison.OrdinalIgnoreCase);

        return new ImportOutcome(result, new WallpaperEngineVideoItemViewModel(result.Video, thumbnail, isCurrent));
    }

    /// <summary>当前搜索框是否放行这一格（导入后判断要不要清空搜索用，与 <see cref="ApplyFilter"/> 同一套规则）。</summary>
    private bool MatchesFilter(WallpaperEngineVideoItemViewModel item)
    {
        var keyword = _searchText.Trim();
        return keyword.Length == 0 || item.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>按 <see cref="SearchText"/> 过滤；选中项被过滤掉时自动选第一个结果。</summary>
    /// <param name="preferCurrent">首次加载时把「当前用着的那个」选上。</param>
    private void ApplyFilter(bool preferCurrent = false)
    {
        var filtered = _all.Where(MatchesFilter).ToList();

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
        var imported = items.Count(item => item.IsPrerendered);
        var suffix = location.WorkshopContentRoot is { Length: > 0 } root
            ? " · " + root
            : string.Empty;
        var importedSuffix = imported > 0 ? Loc.Format("wePicker.importedCountSuffixFormat", imported) : string.Empty;

        return Loc.Format("wePicker.statusFormat", items.Count, withPreview, importedSuffix, suffix);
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
                lines.Add(Loc.Get("wePicker.checkedLocations"));
                lines.AddRange(location.SearchedDirectories
                    .Take(6)
                    .Select(directory => "· " + directory));
                if (location.SearchedDirectories.Count > 6)
                    lines.Add(Loc.Format("wePicker.moreLocationsFormat", location.SearchedDirectories.Count));
            }

            lines.Add(Loc.Get("wePicker.launchOnceHint"));
            return string.Join(Environment.NewLine, lines);
        }

        if (location.WorkshopContentRoot is null)
            return location.Problem;

        return Loc.Format("wePicker.emptyScannedFormat", location.WorkshopContentRoot) + Environment.NewLine
            + Loc.Get("wePicker.emptyScannedDetail");
    }

    private sealed record ScanSnapshot(
        WallpaperEngineLocation Location,
        IReadOnlyList<WallpaperEngineVideoItemViewModel> Items);

    /// <summary>导入结果 + 对应的卡片（失败时卡片为 null）。</summary>
    private sealed record ImportOutcome(MpkgImportResult Result, WallpaperEngineVideoItemViewModel? Item);
}
