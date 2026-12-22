using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Posegraph.Backend;

/// <summary>表情窗口：另一张图只取表情（后端 expression.py，不跑 SAM，CPU 几十毫秒）。</summary>
public sealed partial class BackendClient
{
    /// <summary>上传图片并找出里面所有的脸。</summary>
    public async Task<ExpressionImage> ExpressionImageAsync(byte[] image, CancellationToken ct = default)
    {
        using var content = new ByteArrayContent(image);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var resp = await _http.PostAsync(Url("/expression/images"), content, ct);
        return (await ReadAsync<ExpressionImage>(resp))!;
    }

    /// <summary>只在 box（原图像素 x1,y1,x2,y2）里找脸：找到的脸排第一个。</summary>
    public async Task<ExpressionImage> ExpressionDetectAsync(string imageId, float[] box, CancellationToken ct = default)
    {
        var region = string.Join(",", box.Select(v => v.ToString("0.0", CultureInfo.InvariantCulture)));
        using var resp = await _http.PostAsync(Url($"/expression/images/{imageId}/detect?region={Uri.EscapeDataString(region)}"), null, ct);
        return (await ReadAsync<ExpressionImage>(resp))!;
    }

    /// <summary>把第 face 张脸的表情换成角色的脸部骨骼。reference：角色现在的姿势（脸部骨骼用第一次套用前的原样）；
    /// keep：不换的分组（eyes / brows / mouth / jaw / gaze），保持 reference 里的样子。</summary>
    public async Task<ExpressionSolve> ExpressionSolveAsync(string imageId, int face, string reference, string? race, float strength,
                                                            Dictionary<string, float> gains, IEnumerable<string> keep, bool mirror,
                                                            bool symmetry, CancellationToken ct = default)
    {
        using var resp = await _http.PostAsJsonAsync(Url($"/expression/images/{imageId}/solve"),
            new { face, reference, race, strength, gains, keep = keep.ToArray(), mirror, symmetry }, Json, ct);
        return (await ReadAsync<ExpressionSolve>(resp))!;
    }
}
