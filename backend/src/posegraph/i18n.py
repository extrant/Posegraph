"""返回给插件界面的文字的多语言（简体中文 / 英文）。

插件在每个请求的 Accept-Language 里带上界面语言（zh / en），中间件写入 _lang，
tr() 按它查表（以中文原文为键，查不到原样返回），再用关键字参数格式化。命令行脚本的输出不翻译。
"""

from __future__ import annotations

import os
from contextvars import ContextVar

_lang: ContextVar[str] = ContextVar("lang", default=os.environ.get("POSEGRAPH_LANG", "zh"))


def set_language(header: str | None) -> None:
    code = (header or "").split(",")[0].strip().lower()
    _lang.set("en" if code.startswith("en") else "zh" if code.startswith("zh") else _lang.get())


def tr(text: str, **kwargs) -> str:
    out = EN.get(text, text) if _lang.get() == "en" else text
    return out.format(**kwargs) if kwargs else out


EN = {
    # 视频（video.py）
    "视频不存在（后端重启过？请重新载入）": "Video not found (did the backend restart? Load it again)",
    "无法读取视频（格式不支持或文件损坏）": "Cannot read the video (unsupported format or corrupted file)",
    "读不到这一帧": "Cannot read this frame",
    "至少选一个人": "Select at least one person",
    "截取的时间段太短": "The selected range is too short",
    "帧数太多（{count} 帧）：缩短时间段或降低帧率": "Too many frames ({count}): shorten the range or lower the frame rate",
    "任务不存在（后端重启过？）": "Job not found (did the backend restart?)",
    "任务还没完成": "The job has not finished yet",
    # 面捕（face.py）
    "面捕组件没装（mediapipe 或 face_landmarker 模型）": "Face capture is not installed (mediapipe or the face_landmarker model)",
    "还没有游戏表情数据：在游戏里输入 /posegraph facedump 导出一次": "No game expression data yet: type /posegraph facedump in game once to export it",
    # 表情窗口（expression.py）
    "图片不在了（后端重启过？请重新载入）": "The image is gone (did the backend restart? Load it again)",
    "框里没找到脸：框大一点（包住整个头），或者这张图的画风认不出来，可以改用 GPose 自带的表情":
        "No face found in the box: draw a larger box around the whole head, or this art style can't be recognized - use a built-in GPose expression instead",
    "没找到脸：在图上框出脸再试一次": "No face found: draw a box around the face on the image and try again",
    "框不对：要 x1,y1,x2,y2": "Invalid box: expected x1,y1,x2,y2",
    "没有这张脸（共 {count} 张）": "No such face ({count} found)",
    "角色姿势读不了": "Cannot read the character's pose",
    "读不到角色现在的头部姿势（Brio 姿势里没有 j_kao）": "Cannot read the character's current head pose (j_kao is missing from the Brio pose)",
    "视频从第 {t} 秒起读不出画面（文件可能不完整），读不到选人的那一帧":
        "The video cannot be read from {t}s on (the file may be incomplete), so the frame where people were picked is missing",
    "视频从第 {t} 秒起读不出画面（文件可能不完整），后面沿用最后识别到的姿势":
        "The video cannot be read from {t}s on (the file may be incomplete); the rest keeps the last recognized pose",
    "视频里没找到能用的脸（太小、侧脸或被挡住），表情没套": "No usable face found in the video (too small, turned away or covered); no expression applied",
    "录制参数不对": "Invalid recording parameters",
    "识别原始数据读不了（文件损坏或版本不对）": "Cannot read the recognition data (damaged file or wrong version)",
    "识别原始数据不在了（后端重启过？），请重新上传": "The recognition data is gone (backend restarted?); upload it again",
    "人数和识别时不一样": "The number of people differs from the recognition",
    "时间轴修正的格式不对：{error}": "Timeline corrections are malformed: {error}",
    "frames 应为 [起始帧, 结束帧]": "frames must be [first frame, last frame]",
    "人或帧超出范围": "Person or frame out of range",
    "这一帧没识别到这个人": "This person was not recognized in this frame",
    "姿势 JSON 解析失败": "Could not parse the pose JSON",
    "要给 Brio 读回的姿势和播放器写的姿势": "Both the pose read back from Brio and the pose the player wrote are required",
    "没有这个骨骼组：{group}": "No such bone group: {group}",
    "没装音频组件（PyAV），录出来是无声视频": "The audio component (PyAV) is not installed; the video will be silent",
    "没找到音乐：{name} 里没有声音，同一文件夹里也没有同名的音频文件": "No music found: {name} has no audio and there is no audio file with the same name next to it",
    "配音乐失败，保留了无声视频：{error}": "Adding music failed; kept the silent video: {error}",
    "没装音频组件（PyAV），放不了音乐": "The audio component (PyAV) is not installed; music cannot be played",
    "没有可用的视频编码器：{error}": "No video encoder available: {error}",
    "录制不存在或已结束": "The recording does not exist or has already finished",
    "姿势里没有头部骨骼": "The pose has no head bone",
    "左眼闭": "Left eye closed", "右眼闭": "Right eye closed", "左眼睁大": "Left eye wide", "右眼睁大": "Right eye wide",
    "左眼眯": "Left eye squint", "右眼眯": "Right eye squint", "左眉头高(cm)": "Left inner brow up (cm)", "右眉头高(cm)": "Right inner brow up (cm)",
    "左嘴角上(cm)": "Left mouth corner up (cm)", "右嘴角上(cm)": "Right mouth corner up (cm)",
    "左嘴角外(cm)": "Left mouth corner out (cm)", "右嘴角外(cm)": "Right mouth corner out (cm)",
    "上唇上提(cm)": "Upper lip up (cm)", "下唇下拉(cm)": "Lower lip down (cm)", "下巴张开(cm)": "Jaw open (cm)", "嘴偏向左(cm)": "Mouth shifted left (cm)",
    "头不在画面里": "The head is outside the image",
    "脸太小": "The face is too small",
    "脸上能看清的皮肤太少（脸太小或被挡住）": "Too little of the face's skin is visible (the face is too small or covered)",
    "人在照片里太小，看不清明暗": "the person is too small in the photo to see the shading",
    "；": "; ",
    "没找到脸（插画、遮挡或背对）": "No face found (illustration, covered, or facing away)",
    "找到的脸不是这个人的（可能是旁边的人）": "The face found belongs to someone else (probably the person next to them)",
    "侧脸太多": "The face is turned too far to the side",
    "置信度太低": "Confidence too low",
    # 合理性提示（tuning.LIMITS 与组合检查）
    "腰部转动过大": "Waist rotation too large",
    "胸背单节转动过大，躯干可能折角": "Chest/back segment rotation too large; the torso may kink",
    "颈部转动过大，可能出现细长/折角的脖子（插画常见）": "Neck rotation too large; the neck may look stretched or kinked (common with illustrations)",
    "头部转动过大（插画常见）": "Head rotation too large (common with illustrations)",
    "锁骨转动过大，斜方肌可能隆起、肩部出尖角": "Clavicle rotation too large; the trapezius may bulge and the shoulder spike",
    "上臂扭转过大，肩部辅助骨会变形": "Upper arm twist too large; shoulder helper bones will deform",
    "肘部弯曲超过游戏动画常见最大值（约 130°），肘窝会有褶皱": "Elbow bend beyond the usual in-game maximum (~130°); the inner elbow will crease",
    "肘部有侧向摆动（游戏里肘是纯铰链），蒙皮会扭曲": "Sideways elbow swing (in-game elbows are pure hinges); skinning will twist",
    "手腕转动过大": "Wrist rotation too large",
    "膝盖弯曲过大": "Knee bend too large",
    "膝盖有侧向摆动（游戏里膝是纯铰链）": "Sideways knee swing (in-game knees are pure hinges)",
    "颈和头同向侧倾叠加过大，脖子会显得歪拧（插画常见）": "Neck and head tilt the same way too much; the neck will look twisted (common with illustrations)",
    "左胳膊": "Left arm", "右胳膊": "Right arm", "左腿": "Left leg", "右腿": "Right leg", "、": ", ",
    "{hand}在照片里看不见，手的位置是猜的，可能跑到身体前面或后面": "{hand} can't be seen in the photo; its position is a guess and may end up in front of or behind the body",
    "两只手": "Both hands", "左手": "The left hand", "右手": "The right hand",
    "手在照片里太小，手的朝向可能不准。有更大的原图就换原图": "The hands are very small in this photo, so their orientation may be off. Use a larger original if you have one",
    "{limb}在照片里被挡住了，姿势是猜的，不对就手动调": "{limb} is hidden in the photo; its pose is a guess. Adjust it by hand if it looks wrong",
    "不在画面里、姿势是猜的：{limbs}": "Outside the picture, pose is a guess: {limbs}",
    "照片可能是俯拍，又没找到地面，没法自动扶正：身体会朝镜头倒约 {deg:.0f}°。人本来是直着的话，调「整体旋转」的俯仰":
        "The photo may be taken from above and no floor was found, so it could not be straightened: the body leans about {deg:.0f}° "
        "toward the camera. If the person is actually upright, adjust Pitch under Whole-body rotation",
    "照片可能是仰拍，又没找到地面，没法自动扶正：身体会往后倒约 {deg:.0f}°。人本来是直着的话，调「整体旋转」的俯仰":
        "The photo may be taken from below and no floor was found, so it could not be straightened: the body leans back about {deg:.0f}°. "
        "If the person is actually upright, adjust Pitch under Whole-body rotation",
    "颈和头扭转方向相反，脖子会显得拧": "Neck and head twist in opposite directions; the neck will look wrung",
    "{side}手末端补偿移动了 {shift:.0f}cm（手贴近头/躯干时为保持接触），不满意可调低补偿强度":
        "{side} hand moved {shift:.0f} cm by contact compensation (keeps contact with the head/torso); lower the strength if you dislike it",
    "左": "Left",
    "右": "Right",
    # 种族
    "人族中原 男": "Midlander Hyur (M)", "人族高地 男": "Highlander Hyur (M)", "猫魅 男": "Miqo'te (M)", "敖龙 男": "Au Ra (M)",
    "维埃拉 男": "Viera (M)", "精灵 男": "Elezen (M)", "鲁加 男": "Roegadyn (M)", "硌狮 男": "Hrothgar (M)", "拉拉菲尔 男": "Lalafell (M)",
    "人族中原 女": "Midlander Hyur (F)", "人族高地 女": "Highlander Hyur (F)", "维埃拉 女": "Viera (F)", "精灵 女": "Elezen (F)",
    "鲁加 女": "Roegadyn (F)", "硌狮 女": "Hrothgar (F)", "猫魅 女": "Miqo'te (F)", "敖龙 女": "Au Ra (F)", "拉拉菲尔 女": "Lalafell (F)",
    "中原系男": "Midlander-type (M)", "精灵男": "Elezen (M)", "鲁加系男": "Roegadyn-type (M)", "拉拉菲尔": "Lalafell",
    "中原系女": "Midlander-type (F)", "精灵系女": "Elezen-type (F)", "猫魅系女": "Miqo'te-type (F)",
    "游戏角色的骨长更像{group}，与所选{name}不符（刚换过种族？改体型 MOD？），身体比例会不对":
        "The actor's bone lengths look like {group}, not the selected {name} (race just changed? body mod?); proportions will be off",
    "没有 {code} 的骨架数据，按骨长推断为{group}": "No skeleton data for {code}; inferred {group} from bone lengths",
    "游戏骨长与{name}相差 {pct}%（Customize+ 或改体型 MOD？），按游戏实际骨长计算":
        "Game bone lengths differ from {name} by {pct}% (Customize+ or a body mod?); using the game lengths",
    "游戏骨长与{name}相差 {pct}%，多半是换种族前残留的 Brio 姿势，已改用{name}的标准骨长":
        "Game bone lengths differ from {name} by {pct}%, most likely a Brio pose left over from before a race change; using standard {name} lengths",
    "无法确定种族，按人族中原男计算": "Could not determine the race; using Midlander Hyur (M)",
    "（没有 {code} 的骨架数据）": " (no skeleton data for {code})",
    "未检测到 IVCS 骨骼：手指第三节的弯曲已合并到第二节":
        "IVCS skeleton not detected: the bend of each finger's third joint has been merged into the second",
    # 设备
    "手动指定": "set manually",
    "未检测到 NVIDIA 显卡": "no NVIDIA GPU detected",
    "未检测到 AMD 显卡": "no AMD GPU detected",
    "未检测到可用独立显卡": "no discrete GPU detected",
    "PyTorch 未包含 GPU 支持": "PyTorch built without GPU support",
    "当前 PyTorch 环境不支持此显卡": "GPU not supported by this PyTorch build",
    "可用显存 {free} MB，低于 {need} MB": "{free} MB VRAM free, below {need} MB",
    "可用显存 {free} MB，模型分块搬进显卡": "{free} MB VRAM free, moving the model to the GPU in parts",
    "可用显存 {free} MB": "{free} MB VRAM free",
    # 错误
    "device 只能是 auto / cuda / cpu": "device must be auto / cuda / cpu",
    "无法解码图片：{error}": "Cannot decode the image: {error}",
    "会话不存在（后端重启过？请重新识别）": "Session not found (backend restarted?); please recognize again",
    "识别缓存无法读取：{error}": "Cannot read the recognition cache: {error}",
    "请求体为空": "Empty request body",
    "模型加载失败：{error}": "Model failed to load: {error}",
    "深度图出错，这次不用深度：{error}": "Depth failed, recognizing without depth this time: {error}",
    "权重文件不完整或损坏：{path}。再运行一次安装脚本 Install-Posegraph.bat、选这个后端文件夹，会核对并重新下载（{error}）":
        "The weights file is incomplete or damaged: {path}. Run the installer Install-Posegraph.bat again and choose this backend folder; it checks and re-downloads it ({error})",
    "未检测到人物": "No person detected",
    "找不到人物检测模型：{path}": "Person detection model not found: {path}",
    "后端缺少人物检测组件（onnxruntime），请更新一键包": "The backend is missing the person detection component (onnxruntime); update the backend package",
    "人物框格式不对，应为 x1,y1,x2,y2;…": "Invalid person boxes; expected x1,y1,x2,y2;…",
    "人物框太小或超出图片范围": "A person box is too small or outside the image",
    "人物遮罩要和人物框、遮罩尺寸一起给": "Person masks need person boxes and the mask size",
    "人物遮罩不对：{error}": "Invalid person masks: {error}",
    "焦距要在 {low:.0f}～{high:.0f}mm 之间": "Focal length must be between {low:.0f} and {high:.0f} mm",
    "kind 只能是 auto / photo / anime": "kind must be auto / photo / anime",
    "剩余显存 {free} MB，只够 {n} 路": "{free} MB of VRAM free, enough for {n} at once",
    "可用内存 {free} MB，只够 {n} 路": "{free} MB of RAM available, enough for {n} at once",
    "CPU {cores} 线程，最多 {n} 路": "{cores} CPU threads, at most {n} at once",
    "人物序号超出范围（共 {count} 人）": "Person index out of range ({count} in total)",
    "找不到 SAM 3D Body 源码：{path}，请先运行 scripts/setup_sam3d.ps1": "SAM 3D Body source not found: {path}; run scripts/setup_sam3d.ps1 first",
    "找不到权重：{ckpt} / {mhr}，请先运行 scripts/setup_sam3d.ps1": "Weights not found: {ckpt} / {mhr}; run scripts/setup_sam3d.ps1 first",
}
