using Dalamud.Plugin.Services;

namespace Posegraph;

/// <summary>
/// 从游戏主线程（框架更新）发起会用到 D3D 即时上下文的 Dalamud 贴图调用：读回像素（GetRawImageAsync、SaveTo*Async）、
/// 改尺寸 / 裁切（CreateFromExistingTextureAsync）、截视口。
/// 国服 Dalamud 的 ThreadSafety.IsMainThread 少了 [ThreadStatic]，任何线程都当成主线程；从后台线程调用时赶上主线程
/// 正在 Present，Dalamud 就在后台线程直接用即时上下文，和游戏同时用：轻则卡死，重则 DirectX 致命错误。
/// 在框架更新里发起时不在 Present 中，Dalamud 会老实排队到绘制时做。建贴图（CreateFromRaw / Image）不碰上下文，不用包。
/// </summary>
internal static class GameThread
{
    private static IFramework? _framework;

    public static void Init(IFramework framework) => _framework = framework;

    public static Task<T> Run<T>(Func<Task<T>> call) => _framework is { } framework ? framework.RunOnTick(call) : call();

    public static Task Run(Func<Task> call) => _framework is { } framework ? framework.RunOnTick(call) : call();
}
