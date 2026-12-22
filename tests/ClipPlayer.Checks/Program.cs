// 重算完把片段换进播放器（Posegraph/Video/ClipPlayer.cs 的 ReplaceAsync）的离线检查，用假的游戏线程一帧一帧推进。
// 先编译插件：dotnet build Posegraph/Posegraph.csproj -c Release；再 dotnet run --project tests/ClipPlayer.Checks
using System.Reflection;
using Posegraph.Video;

// 插件引用了 Dalamud 的程序集：运行时从 XIVLauncherCN 的 dev 目录找
var hooks = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"XIVLauncherCN\addon\Hooks\dev");
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    var p = Path.Combine(hooks, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
};
Console.OutputEncoding = System.Text.Encoding.UTF8;
return Checks.All();

/// <summary>假的 IFramework：RunOnFrameworkThread 只排队，Tick 才执行（和从后台线程调用时一样）。</summary>
public class FakeFramework : DispatchProxy
{
    private readonly Queue<Action> _queue = new();

    public void Tick()
    {
        while (_queue.TryDequeue(out var action)) action();
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name != "RunOnFrameworkThread") return null;   // Update 事件的订阅
        var work = (Delegate)args![0]!;
        var result = method.ReturnType.IsGenericType ? method.ReturnType.GetGenericArguments()[0] : typeof(object);
        return GetType().BaseType!.GetMethod(nameof(Queue), BindingFlags.NonPublic | BindingFlags.Instance)!.MakeGenericMethod(result).Invoke(this, [work]);
    }

    private Task<T> Queue<T>(Delegate work)
    {
        var done = new TaskCompletionSource<T>();
        _queue.Enqueue(() => done.SetResult((T)work.DynamicInvoke()!));
        return done.Task;
    }
}

internal static class Checks
{
    private static int _failures;

    private static void Check(bool ok, string what)
    {
        Console.WriteLine($"{(ok ? "通过" : "失败")}  {what}");
        if (!ok) _failures++;
    }

    private static Clip Make(string name) => new()
    {
        Name = name, Fps = 10, Start = 0, FrameCount = 51, ImageSize = [100, 100], People = [], Camera = [],
    };

    public static int All()
    {
        var ctor = typeof(ClipPlayer).GetConstructors().Single();
        var framework = (FakeFramework)DispatchProxy.Create(ctor.GetParameters()[0].ParameterType, typeof(FakeFramework));
        var player = (ClipPlayer)ctor.Invoke([framework, null, null]);
        Clip a = Make("A"), a2 = Make("A 重算"), b = Make("B");

        player.Load(a, [201]);
        framework.Tick();
        player.Load(a2, [201]);
        player.Seek(2);
        Check(player.Clip == a, "Load 之后马上读 Clip 还是旧的（以前第一次修正就是这样丢的）");
        framework.Tick();
        Check(player.Time == 0, "Load 之后马上 Seek 会被清掉（以前重算完会回到开头）");

        player.Load(a, [201]);
        framework.Tick();
        var swap = player.ReplaceAsync(a, a2, [201, null], 2);
        Check(!swap.IsCompleted, "ReplaceAsync 换上之前不算完成");
        framework.Tick();
        Check(swap is { IsCompletedSuccessfully: true, Result: true } && player.Clip == a2, "ReplaceAsync 完成时已经换上了");
        Check(player.Time == 2 && player.Actors.SequenceEqual([201, null]), "停在原来那一秒，角色也对");

        player.Load(a, [201]);
        framework.Tick();
        player.Load(b, [202]);
        framework.Tick();
        player.Seek(1);
        swap = player.ReplaceAsync(a, a2, [201], 3);
        framework.Tick();
        Check(!swap.Result && player.Clip == b && player.Time == 1 && player.Actor == 202, "重算期间打开了别的片段：不换回来，进度和角色都不动");

        player.Load(a, [201]);
        framework.Tick();
        player.Load(b, [202]);   // 和换片段排在同一帧
        swap = player.ReplaceAsync(a, a2, [201], 3);
        framework.Tick();
        Check(!swap.Result && player.Clip == b, "同一帧里刚打开别的片段：也不换回来");

        a.Undo.Push([]);
        player.Load(a, [201]);
        framework.Tick();
        player.Load(b, [201]);
        framework.Tick();
        Check(player.Clip!.Undo.Count == 0, "打开别的片段：撤销记录是空的，不会把上一个片段的修正换过来");
        a.Undo.Push([]);   // 上一个片段的修正这时才算完
        Check(player.Clip.Undo.Count == 0, "上一个片段的修正晚到：也不进这个片段的撤销记录");

        Console.WriteLine(_failures == 0 ? "全部通过" : $"{_failures} 项失败");
        return _failures == 0 ? 0 : 1;
    }
}
