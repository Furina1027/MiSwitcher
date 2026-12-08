using System.Collections;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace MiSwitcher.Views.Controls;

/// <summary>
/// 运行日志面板：虚拟化列表 + 新行自动滚到底。切换页与生成替换包页共用。
/// 只有用户本来就停在底部时才跟随；往上翻看历史时不会被新行拽回去。
/// </summary>
public partial class LogPanel : UserControl
{
    public static readonly DependencyProperty LinesProperty =
        DependencyProperty.Register(nameof(Lines), typeof(IEnumerable), typeof(LogPanel),
            new PropertyMetadata(null, OnLinesChanged));

    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(LogPanel),
            new PropertyMetadata("运行日志"));

    /// <summary>标题栏右侧的附加内容（按钮等）。留空则只显示标题。</summary>
    public static readonly DependencyProperty HeaderContentProperty =
        DependencyProperty.Register(nameof(HeaderContent), typeof(object), typeof(LogPanel),
            new PropertyMetadata(null));

    public IEnumerable? Lines
    {
        get => (IEnumerable?)GetValue(LinesProperty);
        set => SetValue(LinesProperty, value);
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public object? HeaderContent
    {
        get => GetValue(HeaderContentProperty);
        set => SetValue(HeaderContentProperty, value);
    }

    private ScrollViewer? _scroll;
    private INotifyCollectionChanged? _source;
    private bool _stickToBottom = true;
    private bool _scrollQueued;

    public LogPanel()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _scroll = Scroll;
        if (_scroll != null) _scroll.ScrollChanged += OnScrollChanged;
        Attach(Lines as INotifyCollectionChanged);
        _stickToBottom = true;
        _scroll?.ScrollToEnd();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_scroll != null) _scroll.ScrollChanged -= OnScrollChanged;
        Attach(null);
    }

    private static void OnLinesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((LogPanel)d).Attach(e.NewValue as INotifyCollectionChanged);

    private void Attach(INotifyCollectionChanged? source)
    {
        if (_source != null) _source.CollectionChanged -= OnCollectionChanged;
        _source = source;
        if (_source != null) _source.CollectionChanged += OnCollectionChanged;
    }

    /// <summary>
    /// 只在「用户自己滚动」时更新跟随状态。ExtentHeightChange != 0 说明是加行引起的
    /// 范围变化，这一帧的 VerticalOffset 反映的是自动补偿，不能拿来判断用户意图。
    /// </summary>
    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange != 0 || _scroll == null) return;
        _stickToBottom = _scroll.VerticalOffset + _scroll.ViewportHeight >= _scroll.ExtentHeight - 8;
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || _scroll == null) return;
        if (!_stickToBottom || _scrollQueued) return;
        // 生成替换包时每秒几十行，逐行入队一个 BeginInvoke 会让滚动请求堆满调度队列。
        // 已排队就不再重复入队，等它执行时一次滚到底即可。
        _scrollQueued = true;
        // 等新行完成布局再滚，否则滚动范围还是加行之前的
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _scrollQueued = false;
            _scroll?.ScrollToEnd();
        }));
    }
}
