namespace MiSwitcher.Services;

/// <summary>
/// 皮肤的应用入口。皮肤弹层只负责挑图与调不透明度，真正画到窗口背景上的是壳（MainWindow），
/// 所以这里只暴露一个「应用」动作，避免 ViewModel 之间直接互相引用。
/// </summary>
public interface ISkinApplier
{
    /// <summary>把指定皮肤与不透明度写回配置并立即生效；file 为空表示回退到主题色渐变。</summary>
    void Apply(string? file, double opacity);

    /// <summary>
    /// 只改不透明度，不重新解码图片。拖滑杆时每一格都触发，走 Apply 会把整张图重新解码一遍。
    /// </summary>
    void SetOpacity(double opacity);

    /// <summary>配置被别处改动（例如切游戏后背景渐变要跟着换色）时重新读一遍。</summary>
    void Reapply();
}
