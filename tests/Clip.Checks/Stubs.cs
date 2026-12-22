namespace Posegraph
{
    // 真的 Races 引用 Dalamud 类型，这里只要显示名
    public static class Races
    {
        public static string Label(string? code) => code switch { "c0101" => "中原 男", "c0801" => "猫魅 女", _ => code ?? "未知" };
    }
}

namespace Posegraph.Library
{
    public static class ImageLibrary
    {
        public static string Unique(string path) => throw new NotSupportedException("这组检查不写用户的片段文件夹");
    }
}
