using Dalamud.Configuration;
using Posegraph.Backend;

namespace Posegraph;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 2;

    /// <summary>本地 HTTP 端口（Brio 自带 WebAPI 用 42428，这里错开）。</summary>
    public int Port { get; set; } = 42429;

    public bool AutoStartServer { get; set; } = true;

    /// <summary>界面语言：auto（跟随游戏客户端）/ zh / en。</summary>
    public string Language { get; set; } = "auto";

    // ---- 识别后端（backend）
    /// <summary>后端虚拟环境的 python.exe，如 D:\...\backend\.venv\Scripts\python.exe。</summary>
    public string BackendPython { get; set; } = "";

    /// <summary>backend 目录（工作目录）。</summary>
    public string BackendDir { get; set; } = "";

    public int BackendPort { get; set; } = 42430;

    /// <summary>插件加载时自动启动后端。</summary>
    public bool AutoStartBackend { get; set; }

    /// <summary>后端启动后立即加载模型，首次识别不用等（"识别后立即释放"时无效）。</summary>
    public bool PreloadModel { get; set; }

    /// <summary>推理设备：auto（可用显存不足时用 CPU）/ cuda / cpu。</summary>
    public string BackendDevice { get; set; } = "auto";

    /// <summary>识别后空闲多少秒释放模型：0 立即释放（玩游戏时不占显存），-1 常驻。</summary>
    public int ReleaseAfter { get; set; }

    /// <summary>GPU 模式下把 MHR 留在 CPU，显存约省 750MB，每张约慢 0.5 秒。</summary>
    public bool MhrOnCpu { get; set; } = true;

    /// <summary>快速识别（移植自 Fast SAM 3D Body）：左右手合成一批、MHR 不算修正形变。</summary>
    public bool FastRecognition { get; set; } = true;

    /// <summary>识别时用深度模型（MoGe）：镜头焦距、多人按深度修遮罩和远近、找地面扶正。</summary>
    public bool UseDepth { get; set; } = true;

    /// <summary>多图预识别最多同时处理的图片数（1～8），默认串行；从下一批图片生效。</summary>
    public int BatchRecognitionParallelism { get; set; } = 1;

    /// <summary>插件卸载 / 游戏退出时关闭由插件启动的后端。</summary>
    public bool StopBackendOnExit { get; set; } = true;

    /// <summary>后端更新的下载加速前缀（加在 GitHub 地址前面，如 https://gh-proxy.org/），空为直连。</summary>
    public string UpdateProxy { get; set; } = "";

    // ---- 操作习惯
    /// <summary>松开滑杆时自动应用到角色（拖动中只更新预览）。</summary>
    public bool PushOnRelease { get; set; } = true;

    /// <summary>进入 GPose 且 Brio 就绪时自动打开主界面（自动打开的在退出 GPose 时关闭）。</summary>
    public bool AutoOpenInGpose { get; set; } = true;

    /// <summary>游戏界面隐藏时仍显示（默认与 Brio 一致：跟随游戏界面隐藏）。</summary>
    public bool ShowWhenUiHidden { get; set; }

    /// <summary>新图识别完成后立即应用到角色。</summary>
    public bool PushAfterRecognize { get; set; }

    public bool ShowMhrOverlay { get; set; } = true;
    public bool ShowFfxivOverlay { get; set; } = true;
    public bool ShowMhrInStick { get; set; }

    public string LastImageDir { get; set; } = "";
    public string ExportDir { get; set; } = "";

    // ---- 图库
    /// <summary>用户添加的文件夹来源（不复制文件）；自带图库（文档\Posegraph\Images）不在这里。</summary>
    public List<Library.LibrarySource> LibrarySources { get; set; } = new();
    public string LibraryFolder { get; set; } = "";
    public float LibraryThumbSize { get; set; } = 120;
    /// <summary>图库排序（Library.LibrarySort）和方向；时间排序默认新的在前。</summary>
    public int LibrarySort { get; set; }
    public bool LibrarySortAscending { get; set; } = true;

    /// <summary>看过更新日志的插件版本：与当前版本不同时，第一次打开主窗口弹出更新日志。</summary>
    public string LastChangelog { get; set; } = "";

    /// <summary>姿势编辑器（游戏内编辑）的教程看完了没有：第一次用时弹出，要按住 5 秒才能关。</summary>
    public bool EditorTutorialSeen { get; set; }

    // ---- 拆分模式（角色列表）
    /// <summary>角色列表贴在主窗口右边跟着移动。</summary>
    public bool SplitDock { get; set; } = true;

    /// <summary>角色列表的模式：false 拆分（每个角色一张图），true 合并（一张图里的多个人分给各个角色）。</summary>
    public bool SplitMerge { get; set; }

    /// <summary>合并模式「全部应用」后按照片复刻各角色的站位（以基准人物的角色为准）。</summary>
    public bool MergePlacement { get; set; } = true;

    /// <summary>构图框：显示、比例（"photo" 为当前照片，或 "3:2" 等）、竖构图、框外压暗、参考线（0 无 1 三分 2 中心 3 黄金分割）。</summary>
    public bool FrameShow { get; set; }
    public string FrameAspect { get; set; } = "photo";
    public bool FramePortrait { get; set; }
    /// <summary>构图框用照片比例时的朝向：0 按照片，1 强制横，2 强制竖（比例取倒数，照片会被裁掉一部分）。</summary>
    public int FramePhotoOrientation { get; set; }
    public float FrameDim { get; set; } = 0.6f;
    public int FrameGuides { get; set; } = 1;

    /// <summary>原图参考：叠原图（不透明度，0 为不叠）、画原图骨架。只画在界面层，截图里没有。</summary>
    public float FramePhotoAlpha { get; set; }
    public bool FramePhotoSkeleton { get; set; }

    /// <summary>截图文件夹；空为 文档\Posegraph\Screenshots。</summary>
    public string ScreenshotDir { get; set; } = "";

    /// <summary>截图兼容模式（存档里沿用旧名）：自动藏起游戏界面和插件窗口，拷屏幕上的最终画面（带 ReShade 等后期），截完恢复。</summary>
    public bool ShotReShade { get; set; }
    /// <summary>
    /// 上次复刻镜头选的转向：0 普通，1 顺旋（镜头侧倒 90°，游戏里人头朝左，截图顺时针转回正），-1 逆旋（反过来）。
    /// 拍竖图时游戏照常横屏（ReShade 的深度效果不出问题）；构图框、原图参考跟着躺下来，截图转回正的。
    /// </summary>
    public int CameraRotation { get; set; }

    /// <summary>视频：上次打开视频的文件夹、识别帧率、平滑程度。</summary>
    public string LastVideoDir { get; set; } = "";
    public int VideoFps { get; set; } = 10;
    public float VideoSmooth { get; set; } = 0.5f;
    public bool VideoFace { get; set; } = true;
    public float VideoFaceStrength { get; set; } = 1f;                       // 视频表情强度（后端再打七折）
    public Dictionary<string, float> VideoFaceGains { get; set; } = new();   // 分项权重：eyes / brows / mouth / jaw / gaze
    public int VideoRecordFps { get; set; } = 30;   // 录成视频的帧率，0 = 跟片段一样

    /// <summary>表情页：另一张图只取表情。强度、分项权重（eyes / brows / mouth / jaw / gaze）、不换的分组（保持角色原样）、
    /// 左右翻转、侧脸时补全另一半脸、上次打开图片的文件夹。都是新加的字段，旧配置读进来就是这些默认值。</summary>
    public float ExpressionStrength { get; set; } = 1f;
    public Dictionary<string, float> ExpressionGains { get; set; } = new();
    public List<string> ExpressionKeep { get; set; } = [];
    public bool ExpressionMirror { get; set; }
    public bool ExpressionSymmetry { get; set; } = true;
    public string LastExpressionDir { get; set; } = "";

    /// <summary>视频播放：循环、控制镜头、走动模式（固定机位，角色在场景里走；关掉是跟拍）。</summary>
    public bool VideoLoop { get; set; } = true;
    public bool VideoDriveCamera { get; set; } = true;
    public bool VideoWalk { get; set; }
    public int VideoWalkCamera { get; set; }          // 走动模式的机位：WalkCamera（原运镜 / 固定机位 / 平滑跟拍 / 定点摇镜）
    public int VideoHiddenCamera { get; set; } = 1;   // 原运镜拍不到人时：HiddenCamera（照原视频 / 平滑跟拍 / 定点摇镜）
    public bool VideoMusic { get; set; } = true;      // 录成视频时配上原视频的音乐
    public bool VideoPlayMusic { get; set; } = true;  // 播放片段时同步放原视频的音乐
    public float VideoMusicVolume { get; set; } = 0.8f;

    /// <summary>灯光：转镜头时灯跟着转（始终从镜头这一侧照亮脸）。</summary>
    public bool LightFollowCamera { get; set; } = true;

    /// <summary>灯光：Posegraph 给打光的角色换了姿势、或角色被挪动 / 转身后，自动重新读脸再摆。</summary>
    public bool LightFollowSubject { get; set; } = true;

    /// <summary>灯光的打光范围：auto（看游戏镜头拍到多少）/ face / half / full。</summary>
    public string LightFraming { get; set; } = "auto";

    /// <summary>灯光照谁：single（主窗口选的角色）/ group（勾选的人一套灯罩住）/ each（每人一套）/ auto（近的合一套、远的各一套）。</summary>
    public string LightPeople { get; set; } = "single";

    /// <summary>自动镜头（构图页）：景别 ecu / close / mcu / medium / cowboy / full / wide。以下都是新字段，旧配置用默认值。</summary>
    public string AutoShotSize { get; set; } = "mcu";

    /// <summary>自动镜头：角度 front / slight / threequarter / side / back。</summary>
    public string AutoShotAngle { get; set; } = "threequarter";

    /// <summary>自动镜头：高低 top / high / slighthigh / eye / slightlow / low。</summary>
    public string AutoShotHeight { get; set; } = "eye";

    /// <summary>自动镜头：镜头在角色哪一边（1 / -1）；0 跟着镜头现在在的那一边。</summary>
    public int AutoShotSide { get; set; }

    /// <summary>自动镜头：等效焦距（mm）；0 按景别自动，-1 不改现在的焦距。</summary>
    public float AutoShotFocal { get; set; }

    /// <summary>自动镜头：荷兰角（度）。</summary>
    public float AutoShotDutch { get; set; }

    /// <summary>自动镜头：视线留空（侧着拍时把人放在一边，视线前面留出空间；不勾放在正中）。字段名沿用旧的「三分构图」，旧存档照常读。</summary>
    public bool AutoShotThirds { get; set; } = true;

    /// <summary>构图页的构图体检：实时检查切关节、头顶留白、视线朝向等，列出问题并在游戏画面上标出。新字段，旧配置默认开。</summary>
    public bool ShotCheckShow { get; set; } = true;

    /// <summary>灯光方案的显示：false 卡片（球上的小图），true 按钮（只列名字）；两种都自动换行。新字段，旧配置默认卡片。</summary>
    public bool LightRigButtons { get; set; }

    /// <summary>灯光方案卡片收起成一行（左右滑）；false 展开成几行。新字段，旧配置默认展开。</summary>
    public bool LightRigCardsCollapsed { get; set; }

    /// <summary>灯光：3D 布光窗口（贴在灯光窗口右边）展开着。</summary>
    public bool LightSceneOpen { get; set; } = true;

    /// <summary>灯光：在游戏画面里摆灯（GPose 里灯光窗口开着时，在画面上画灯的手柄、直接拖），见 LightingOverlay。</summary>
    public bool LightInGameHandles { get; set; } = true;

    /// <summary>用户拖过遮罩片窗口：之后打开时不再自动贴到灯光窗口旁边，留在用户放的地方。</summary>
    public bool GoboWindowMoved { get; set; }

    /// <summary>灯光：给角色套主窗口的图时，这张图在图库里存过灯光就一并恢复。</summary>
    public bool LightRestoreFromLibrary { get; set; } = true;

    /// <summary>灯光 3D 视图的显示选项（专业）：聚光锥、柔和边、镜头、轨道、光照预览球；拖灯方式：自由移动、角度吸附。</summary>
    public bool LightShowCones { get; set; } = true;
    public bool LightShowSoftEdge { get; set; }
    public bool LightShowCamera { get; set; } = true;
    public bool LightShowOrbit { get; set; } = true;
    public bool LightShowPreview { get; set; } = true;
    public bool LightFreeMove { get; set; }
    public bool LightSnap { get; set; }

    /// <summary>自己存的灯光方案（LightRig 的 JSON，灯的位置相对脸和镜头）。</summary>
    public List<string> LightRigs { get; set; } = [];

    /// <summary>合并模式 3D 页叠加其他人的骨架（洋葱皮），看清相对位置。</summary>
    public bool ShowOnion { get; set; } = true;

    /// <summary>合并模式找人用的检测模型：auto（先真人，找不到再插画）/ photo / anime。</summary>
    public string MergeDetector { get; set; } = "auto";

    /// <summary>新图默认使用的预设：photo / illustration。</summary>
    public string DefaultPreset { get; set; } = "photo";

    /// <summary>0.3.4～0.3.10 按预设自动保存的调整值。已不再使用：新图片一律用默认值，每张图的值随「保存修正」存进这张图（留着字段免得旧配置读不进来）。</summary>
    public Dictionary<string, RetargetParams> SavedParams { get; set; } = new();
}
