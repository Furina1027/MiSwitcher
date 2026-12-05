namespace MiSwitcher.Services;

/// <summary>
/// 全局操作闸门：切换、采集 Persistent、生成替换包同一时间只允许一个。
/// 所有方法都应在 UI 线程调用；StateChanged / CancelRequested 也在 UI 线程触发。
/// </summary>
public sealed class OperationGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private bool _busy;

    public bool IsBusy => _busy;

    /// <summary>操作开始/结束时触发，用于刷新按钮可用状态。</summary>
    public event Action? StateChanged;

    /// <summary>请求当前操作取消（关窗时使用）。</summary>
    public event Action? CancelRequested;

    public bool TryEnter()
    {
        if (!_semaphore.Wait(0)) return false;
        _busy = true;
        StateChanged?.Invoke();
        return true;
    }

    public void Exit()
    {
        if (!_busy) return;
        _busy = false;
        _semaphore.Release();
        StateChanged?.Invoke();
    }

    public void RequestCancel() => CancelRequested?.Invoke();
}
