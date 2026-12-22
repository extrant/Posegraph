// ImageLibrary 的「存进图库的灯光」只用到这两个类型的名字，这里不需要真的灯光代码。
namespace Posegraph.Lighting;

public sealed record LightRig(string Id);

public readonly record struct RigTweaks(float Brightness);
