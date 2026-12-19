using System.Text.Json;
using System.Windows.Threading;
using Absentia.App.Localization;
using Absentia.App.Mvvm;
using Absentia.Core;

namespace Absentia.App.ViewModels;

public sealed partial class LockScreenEditorViewModel
{
    private const int MaxUndoDepth = 100;
    private static readonly TimeSpan HistoryIdleWindow = TimeSpan.FromMilliseconds(700);

    private readonly List<LockScreenLayout> _undoSnapshots = [];
    private readonly List<LockScreenLayout> _redoSnapshots = [];
    private LockScreenLayout? _historyCommitted;
    private LockScreenLayout? _historyPendingBaseline;
    private bool _historyPending;
    private DispatcherTimer? _historyTimer;
    private bool _applyingHistory;

    public RelayCommand UndoCommand { get; private set; } = null!;
    public RelayCommand RedoCommand { get; private set; } = null!;

    private bool CanUndo => _historyPending || _undoSnapshots.Count > 0;
    private bool CanRedo => _redoSnapshots.Count > 0;

    /// <summary>构造完初始组件后调用：把当前编辑结果当成 Undo 栈的基线。</summary>
    private void ResetHistory()
    {
        _historyTimer?.Stop();
        _historyPending = false;
        _historyPendingBaseline = null;
        _undoSnapshots.Clear();
        _redoSnapshots.Clear();
        _historyCommitted = ToLayout();
        UndoCommand?.RaiseCanExecuteChanged();
        RedoCommand?.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// 任何会改变编辑结果的入口都调这个（属性/拖动由 OnItemModelChanged，结构操作用命令单独调）。
    /// 第一次改动先记下基线；之后 700ms 内的连续改动合并成同一步 Undo。
    /// </summary>
    private void RecordHistoryChange()
    {
        if (_applyingHistory)
            return;

        // 一旦有新改动，原来的 redo 分支就作废。
        _redoSnapshots.Clear();

        if (!_historyPending)
        {
            _historyPending = true;
            _historyPendingBaseline = _historyCommitted ?? ToLayout();
        }

        if (_historyTimer is null)
        {
            _historyTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = HistoryIdleWindow };
            _historyTimer.Tick += OnHistoryTimerTick;
        }
        _historyTimer.Stop();
        _historyTimer.Start();
        UndoCommand?.RaiseCanExecuteChanged();
        RedoCommand?.RaiseCanExecuteChanged();
    }

    private void OnHistoryTimerTick(object? sender, EventArgs e) => CommitPendingHistory();

    /// <summary>把挂起的改动提交成一步 Undo；内容没变化（例如已在对齐位置再点一次）不新增空步骤。</summary>
    private void CommitPendingHistory()
    {
        _historyTimer?.Stop();
        if (!_historyPending)
            return;

        _historyPending = false;
        var baseline = _historyPendingBaseline ?? ToLayout();
        _historyPendingBaseline = null;
        var current = ToLayout();

        if (!LayoutsEqual(baseline, current))
        {
            _undoSnapshots.Add(baseline);
            if (_undoSnapshots.Count > MaxUndoDepth)
                _undoSnapshots.RemoveAt(0);
        }

        _historyCommitted = current;
        UndoCommand?.RaiseCanExecuteChanged();
        RedoCommand?.RaiseCanExecuteChanged();
    }

    private void Undo()
    {
        CommitPendingHistory();
        if (_undoSnapshots.Count == 0)
            return;

        var current = ToLayout();
        var previous = _undoSnapshots[^1];
        _undoSnapshots.RemoveAt(_undoSnapshots.Count - 1);
        _redoSnapshots.Add(current);
        RestoreHistorySnapshot(previous);
        _historyCommitted = ToLayout();
        IsDirty = true;
        StatusText = Loc.Get("editor.status.undone");
        StatusIsError = false;
        UndoCommand.RaiseCanExecuteChanged();
        RedoCommand.RaiseCanExecuteChanged();
    }

    private void Redo()
    {
        CommitPendingHistory();
        if (_redoSnapshots.Count == 0)
            return;

        var current = ToLayout();
        var next = _redoSnapshots[^1];
        _redoSnapshots.RemoveAt(_redoSnapshots.Count - 1);
        _undoSnapshots.Add(current);
        RestoreHistorySnapshot(next);
        _historyCommitted = ToLayout();
        IsDirty = true;
        StatusText = Loc.Get("editor.status.redone");
        StatusIsError = false;
        UndoCommand.RaiseCanExecuteChanged();
        RedoCommand.RaiseCanExecuteChanged();
    }

    private void RestoreHistorySnapshot(LockScreenLayout snapshot)
    {
        _applyingHistory = true;
        try
        {
            ClearSelection();
            foreach (var item in Components.ToList())
                RemoveItem(item);
            _dragOrigins.Clear();

            CanvasWidth = snapshot.CanvasWidth;
            CanvasHeight = snapshot.CanvasHeight;
            foreach (var component in snapshot.Components)
                AddItem(new ComponentItemViewModel(LockScreenComponentFactory.Clone(component), _previewScale));

            RefreshPreviews();
            RefreshCanvasBackground();
        }
        finally
        {
            _applyingHistory = false;
        }
    }

    private static bool LayoutsEqual(LockScreenLayout left, LockScreenLayout right) =>
        string.Equals(JsonSerializer.Serialize(left), JsonSerializer.Serialize(right), StringComparison.Ordinal);
}
