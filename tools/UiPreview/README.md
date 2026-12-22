# UiPreview：离线界面截图

不进游戏，直接运行插件的真实窗口代码（`Posegraph.dll`），用 Dalamud 自带的 cimgui 生成绘制数据，再用 SkiaSharp 软件光栅化成 PNG。
用来快速检查排版（默认窗口大小下有没有裁切）、制作 README / 教程 / 更新日志的截图。

## 用法

先编译插件（Release），再：

```
dotnet run -c Release -- all --out shots
dotnet run -c Release -- main changelog --lang en --scale 1.25 --out shots_en
```

- 不带场景名时列出全部场景；`all` 为全部
- `--lang zh|en` 界面语言，`--scale` 界面缩放（对应 Dalamud 的全局缩放）
- 每个场景输出一张按窗口裁切的 PNG

场景在 `Scenes.cs` 里加：设好窗口状态，调用 `app.Shot(...)`。

## 原理与限制

- 字体用 Dalamud 资源目录里的 Noto Sans CJK 与 FontAwesome（`%AppData%\XIVLauncherCN\dalamudAssets\dev\UIRes`），颜色用 Dalamud 默认主题，插件窗口再套自己的主题，和游戏里看到的基本一致
- Dalamud 服务（`IDalamudPluginInterface`、`ITextureProvider` 等）是替身（`Stub.cs`、`Services.cs`）；
  依赖游戏的静态成员（字体、界面缩放）和读游戏内存 / Brio IPC 的入口用 Harmony 换掉（`Host.cs`、`PluginPatches.cs`）
- 不能读 `UiBuilder.DefaultFontSizePx` 这类取游戏服务配置的成员，离线时会一直等待
- 需要识别结果的画面（图像叠加、3D 骨架）要后端在线（见下面的教程截图）；其余场景都是未识别状态
- Skia 遇到纹理坐标共线的三角形会跳过，纯色和整数粗细的抗锯齿线都按顶点颜色画（`SkiaRenderer.cs`）

## 教程截图

教程正文在 <https://extrant.github.io/posegraph/guide/>（源码在 extrant.github.io 仓库的 `guide-src`），
截图更新后要一并拷到那边的 `src/assets/<语言>`。`docs/tutorial` 里的图这样生成（需要本机后端在默认端口 42430 运行，第一次会真实识别示例图，之后读缓存）：

```
dotnet run -c Release -- tut-empty tut-image tut-3d tut-tuning tut-hints tut-settings tut-library tut-split tut-aux tut-changelog tut-idle ^
    --demo ..\..\docs\tutorial\images --lang zh --out shots_zh
python annotate.py shots_zh ..\..\docs\tutorial\images\zh --lang zh
```

编辑器相关的三张（`tut-editor` 编辑面板、`tut-editor-help` 编辑器教程窗口、`tut-support` 支持窗口）接在 `tut-image` 后面一起跑；
`tut-editor` 要一份姿势：环境变量 `POSEGRAPH_SKELETON`（骨架 JSON，含 names / parents）和 `POSEGRAPH_POSE`（Brio 姿势文件）。

英文把 `zh` 换成 `en`。`--demo` 用临时目录里的图库和识别缓存（不碰自己的图库，个人图片不会被拍进教程），GPose 里放几个假角色。
`tut-image`、`tut-split` 自己的图已经换成动画，`tut-image` 仍要在 `tut-3d`、`tut-tuning`、`tut-hints`、`tut-split` 之前（它们沿用同一个识别结果）。
`tut-idle`（转换为 idle 窗口）离线没有游戏的 Havok：青色是后端真实算出的姿势，灰色「原版」是骨架绑定姿势放下手臂的示意站姿。

主窗口的另外几页和灯光（不用标注，直接拷进 `docs/tutorial/images/<语言>`）：

- `tut-composition`（假镜头，自动构图已经摆好的样子）、`main-status`（状态点弹出层，后端没连上的样子）→ `tut-status.png`；都单独跑，和别的 `tut-*` 一起跑会碰到游戏镜头的空指针
- `tut-rings`（3D 页选中关节）、`tut-expression`（表情窗口）接在 `tut-image` 后面跑；`tut-merge`（合并模式，双人示例图）单独跑，都要后端在线
- `lighting`（`LIGHTING_H=680 LIGHTING_RIG_COLLAPSED=1`，方案收成一行）→ `tut-lighting.png`
- `lighting`（`LIGHTING_H=680 LIGHTING_GOBO=pick`）截出下面的遮罩片窗口 → `tut-gobo.png`；`gobo-window`（`GOBO_H=520`）的 `-adjust.png`、`-layers.png` → `tut-gobo-adjust.png`、`tut-gobo-layers.png`。
  遮罩片缩略图离线要 `GOBO_PNG_DIR`（游戏贴图转成的 PNG）和 `GOBO_CUSTOM_DIR`（自定义图片）

`annotate.py` 按 `tutorial_annotations.json` 在截图上放编号标记或高亮框，说明文字按编号列在右侧。
坐标是截图像素；英文文字更长、位置不同时用 `at_en` / `box_en`，编号挤在一起时用 `dir` 换个方向。

## 教程动画

`clip-*` 场景（`ClipScenes.cs`）逐帧画插件界面，直接压成静音 mp4 和封面 webp，拷到教程网站的 `public/clips/<语言>`（去掉文件名里的 `clip-`）：

```
dotnet run -c Release -- clip-joint --demo ..\..\docs\tutorial\images --display 1700x1100 --scale 1.5 --lang zh --out clips_zh
```

- 环境变量 `CLIP_FFMPEG` 是 ffmpeg.exe 的路径；`CLIP_STILL=1` 只出静态帧，用来核对位置
- `clip-first-pose`、`clip-library`、`clip-split` 用 `--display 1800x1100`，要后端在线；先预加载模型，再设 `DEMO_FRESH=1` 清掉示例图的识别缓存，才录得到「识别中」。「应用」没有游戏角色可用，录像里等一会儿就当成功
- `clip-joint` 要后端在线；`clip-gobo` 要 `GOBO_CUSTOM_DIR`；英文的 `clip-light-rigs` 要 `CLIP_TAB=80,105`（「电影感」页签的位置）
- `clip-hints`、`clip-idle`、`clip-gobo-layers` 用 `--display 1800x1100`，前两个要后端在线。`clip-gobo-layers` 的 `GOBO_CUSTOM_DIR` 里放两张图：中文 `窗格.png`、`树影.png`，英文 `Window.png`、`Leaves.png`；画面上会显示这个路径，所以在别处建 `Documents\Posegraph\Gobos`，用相对路径传
  - 英文按钮位置不同：`clip-hints` 设 `CLIP_HINTS=349,165 CLIP_3D=193,165`；`clip-idle` 设 `CLIP_TURN=954,770 CLIP_FORWARD=608,724`；`clip-gobo-layers` 设 `CLIP_PICK=455,455 CLIP_LEAVES=80,460`

## 横幅

`make_banner.py` 生成更新日志窗口的横幅 `Posegraph/Changelog/banner.png`（几个识别出的姿势画成骨架节点图）：

```
python make_banner.py ../../backend/outputs/dancing.npz ../../backend/outputs/flex.npz ...
```
