"""录制的视频配上原视频的音乐（PyAV：画面直接拷贝，音乐解码后从指定时刻截一段、重新编码成 AAC）。

音乐来源：给的文件里有音轨就用它；没有（比如网站下载的视频画面、声音分成两个文件）就在同一文件夹里
找同名的音频文件（.m4a .mp3 .aac .wav .ogg .opus .webm .flac）。PyAV 没装时不合成，录制照常是无声视频。
"""

from __future__ import annotations

import shutil
from pathlib import Path

import numpy as np

AUDIO_EXTS = (".m4a", ".mp3", ".aac", ".wav", ".ogg", ".opus", ".webm", ".flac", ".mp4", ".mkv", ".mov")
RATE = 48000


def available() -> bool:
    try:
        import av  # noqa: F401
    except ImportError:
        return False
    return True


def _has_audio(path: Path) -> bool:
    import av

    try:
        with av.open(str(path)) as c:
            return any(s.type == "audio" for s in c.streams)
    except Exception:
        return False


def find_source(path: Path) -> Path | None:
    """有音轨的文件：自己，或同一文件夹里同名的音频文件。"""
    path = Path(path)
    if path.is_file() and _has_audio(path):
        return path
    for ext in AUDIO_EXTS:
        other = path.with_suffix(ext)
        if other != path and other.is_file() and _has_audio(other):
            return other
    return None


def mux(video: Path, source: Path, start: float, out: Path) -> float:
    """video（无声 mp4）+ source 从 start 秒起的音乐 → out。返回配上的音乐秒数。"""
    import av

    with av.open(str(video)) as vin, av.open(str(source)) as ain, av.open(str(out), "w", format="mp4") as dst:
        vs = vin.streams.video[0]
        duration = float(vs.frames / vs.average_rate) if vs.frames and vs.average_rate else float(vin.duration or 0) / av.time_base
        v_out = dst.add_stream(template=vs)
        a_src = ain.streams.audio[0]
        start += _video_start(ain)
        a_out = dst.add_stream("aac", rate=RATE)
        a_out.layout = "stereo"
        a_out.bit_rate = 192000

        for packet in vin.demux(vs):
            if packet.dts is None:
                continue
            packet.stream = v_out
            dst.mux(packet)

        resampler = av.AudioResampler(format="fltp", layout="stereo", rate=RATE)
        if start > 0:
            ain.seek(int(start / a_src.time_base), stream=a_src, backward=True, any_frame=False)
        need = int(round(duration * RATE))
        got = 0
        pts = 0
        for frame in ain.decode(a_src):
            if frame.pts is None:
                continue
            t0 = float(frame.pts * a_src.time_base)
            for rf in resampler.resample(frame):
                data = rf.to_ndarray()
                skip = int(round((start - t0) * RATE)) if t0 < start else 0
                t0 += data.shape[1] / RATE
                if skip >= data.shape[1]:
                    continue
                data = data[:, max(0, skip):][:, :need - got]
                if data.shape[1] == 0:
                    continue
                piece = av.AudioFrame.from_ndarray(np.ascontiguousarray(data), format="fltp", layout="stereo")
                piece.sample_rate = RATE
                piece.pts = pts
                pts += data.shape[1]
                got += data.shape[1]
                for p in a_out.encode(piece):
                    dst.mux(p)
            if got >= need:
                break
        for p in a_out.encode(None):
            dst.mux(p)
    return got / RATE


def add_music(video: Path, source: Path, start: float) -> float:
    """给录好的 video 配上音乐（就地替换）。返回配上的秒数；失败抛异常（视频保持原样）。"""
    video = Path(video)
    tmp = video.with_name(video.stem + ".music" + video.suffix)
    try:
        seconds = mux(video, source, start, tmp)
        video.unlink(missing_ok=True)
        shutil.move(str(tmp), str(video))
        return seconds
    finally:
        tmp.unlink(missing_ok=True)


# ---------------------------------------------------------------- 播放时的音乐（插件按片段时间同步放）

PLAY_RATE = 44100
LEAD_MIN = 0.03
_pcm_cache: dict = {}   # (路径, 修改时间, 大小) → (帧, 2) int16，只留最近两个
_pcm_lock = __import__("threading").Lock()


def _video_start(container) -> float:
    """视频轨从容器时间的第几秒开始（片段的 0 秒是第一帧画面）；没有视频轨时 0。"""
    for s in container.streams.video:
        if s.start_time is not None and s.time_base is not None:
            return float(s.start_time * s.time_base)
    return 0.0


def _align(data: np.ndarray, lead: float) -> np.ndarray:
    """音乐比画面晚 lead 秒开始：前面补静音；早开始（负数）：裁掉。差不到 LEAD_MIN 秒不管（编码器自己的零头）。"""
    if abs(lead) < LEAD_MIN:
        return data
    n = int(round(lead * PLAY_RATE))
    return np.concatenate([np.zeros((n, 2), np.int16), data]) if n > 0 else data[-n:]


def pcm(path: Path) -> np.ndarray:
    """整个文件解码成 44.1kHz 立体声 int16，和画面对齐：第 0 个采样对应第一帧画面（缓存，同一首歌反复拖进度不用重新解码）。"""
    import av

    path = Path(path)
    st = path.stat()
    key = (str(path), st.st_mtime, st.st_size)
    with _pcm_lock:
        if key in _pcm_cache:
            return _pcm_cache[key]
    chunks, lead = [], None
    with av.open(str(path)) as c:
        stream = c.streams.audio[0]
        begin = _video_start(c) if c.streams.video else None
        resampler = av.AudioResampler(format="s16", layout="stereo", rate=PLAY_RATE)
        for frame in c.decode(stream):
            if lead is None:
                lead = 0.0 if begin is None or frame.pts is None else float(frame.pts * stream.time_base) - begin
            for rf in resampler.resample(frame):
                chunks.append(rf.to_ndarray().reshape(-1, 2))
        for rf in resampler.resample(None):
            chunks.append(rf.to_ndarray().reshape(-1, 2))
    data = np.concatenate(chunks) if chunks else np.zeros((0, 2), np.int16)
    data = _align(data, lead or 0.0)
    with _pcm_lock:
        while len(_pcm_cache) >= 2:
            _pcm_cache.pop(next(iter(_pcm_cache)))
        _pcm_cache[key] = data
    return data


def wav(source: Path, start: float, end: float, speed: float = 1.0, volume: float = 1.0) -> bytes:
    """source 从 start 到 end 秒（原视频时间）的一段，按 speed 变速（像磁带，音调跟着变）、按 volume 缩放，打包成 WAV。"""
    import io
    import wave

    data = pcm(source)
    a = int(np.clip(round(start * PLAY_RATE), 0, len(data)))
    b = int(np.clip(round(end * PLAY_RATE), a, len(data)))
    seg = data[a:b].astype(np.float32)
    if abs(speed - 1.0) > 1e-3 and len(seg) > 1:
        n = max(1, int(len(seg) / speed))
        x = np.linspace(0, len(seg) - 1, n)
        seg = np.stack([np.interp(x, np.arange(len(seg)), seg[:, ch]) for ch in range(2)], axis=1)
    seg = np.clip(seg * float(np.clip(volume, 0.0, 2.0)), -32768, 32767).astype(np.int16)
    buf = io.BytesIO()
    with wave.open(buf, "wb") as w:
        w.setnchannels(2)
        w.setsampwidth(2)
        w.setframerate(PLAY_RATE)
        w.writeframes(seg.tobytes())
    return buf.getvalue()


def ogg(source: Path, start: float, end: float, volume: float = 1.0, quality_kbps: int = 160) -> bytes:
    """source 从 start 到 end 秒的一段编码成 Ogg Vorbis（44.1kHz 立体声），舞蹈模组的音乐用（游戏的 scd 只认 Vorbis）。
    比整首短时末尾不补静音；start 为负时前面补静音（音乐比动作晚开始）。"""
    import io

    import av

    data = pcm(source)
    a = int(round(start * PLAY_RATE))
    b = int(np.clip(round(end * PLAY_RATE), 0, len(data)))
    lead = max(0, -a)
    seg = data[max(0, a):b].astype(np.float32) / 32768.0
    if lead:
        seg = np.concatenate([np.zeros((lead, 2), np.float32), seg])
    seg = np.clip(seg * float(np.clip(volume, 0.0, 2.0)), -1.0, 1.0)
    buf = io.BytesIO()
    with av.open(buf, "w", format="ogg") as dst:
        stream = dst.add_stream("libvorbis", rate=PLAY_RATE)
        stream.layout = "stereo"
        stream.bit_rate = quality_kbps * 1000
        planar = np.ascontiguousarray(seg.T)
        step = 4096
        for i in range(0, planar.shape[1], step):
            frame = av.AudioFrame.from_ndarray(np.ascontiguousarray(planar[:, i:i + step]), format="fltp", layout="stereo")
            frame.sample_rate = PLAY_RATE
            frame.pts = i
            for p in stream.encode(frame):
                dst.mux(p)
        for p in stream.encode(None):
            dst.mux(p)
    return buf.getvalue()
