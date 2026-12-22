"""视频取帧和音乐对齐：可变帧率、文件不完整、音轨比画面晚开始；以及会话存档损坏、上传副本清理。"""
import os
import sys
import tempfile
import time
import unittest
from fractions import Fraction
from pathlib import Path
from unittest.mock import patch

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
from posegraph import app as service
from posegraph import audio, session_archive, video

try:
    import av
except ImportError:
    av = None


def write_mp4(path: Path, stamps: list[float], tone_from: float | None = None) -> None:
    """第 k 帧整张灰度 = 10 + 4k，显示在 stamps[k] 秒；tone_from：从这一秒开始有声音。"""
    with av.open(str(path), "w") as c:
        v = c.add_stream("mpeg4", rate=30)
        v.width, v.height, v.pix_fmt, v.time_base = 64, 48, "yuv420p", Fraction(1, 1000)
        v.codec_context.time_base = Fraction(1, 1000)
        v.gop_size = 12
        a = c.add_stream("aac", rate=44100) if tone_from is not None else None
        if a is not None:
            a.layout = "mono"
        for k, t in enumerate(stamps):
            f = av.VideoFrame.from_ndarray(np.full((48, 64, 3), 10 + 4 * k, np.uint8), format="rgb24")
            f.pts, f.time_base = round(t * 1000), Fraction(1, 1000)
            for p in v.encode(f):
                c.mux(p)
        for p in v.encode(None):
            c.mux(p)
        if a is not None:
            for i in range(40):
                f = av.AudioFrame.from_ndarray(np.full((1, 1024), 0.5, np.float32) * np.sin(np.arange(1024) * 0.1).astype(np.float32),
                                               format="fltp", layout="mono")
                f.sample_rate, f.pts, f.time_base = 44100, round(tone_from * 44100) + i * 1024, Fraction(1, 44100)
                for p in a.encode(f):
                    c.mux(p)
            for p in a.encode(None):
                c.mux(p)


def index_of(rgb: np.ndarray) -> int:
    return round((float(rgb.mean()) - 10) / 4)


@unittest.skipIf(av is None, "没装 PyAV")
class TimingTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.path = Path(folder.name) / "v.mp4"

    def test_uneven_frame_rate_picks_the_frame_shown_at_that_time(self):
        stamps = [k / 30 for k in range(20)] + [20 / 30 + k / 10 for k in range(20)]   # 前面 30 帧/秒，后面掉到 10
        write_mp4(self.path, stamps)
        info = video.open_video(self.path)
        self.assertIsNotNone(info.stamps)
        self.assertAlmostEqual(info.duration, stamps[-1], delta=0.15)
        for start in (0.0, 1.0):
            times = video.sample_times(start, stamps[-1], 10)
            want = [int(np.abs(np.array(stamps) - t).argmin()) for t in times]
            got = [index_of(rgb) for _, rgb in video.iter_frames(info, times)]
            self.assertEqual(len(got), len(want))
            self.assertLessEqual(np.abs(np.array(got) - want).max(), 1)
        # 选人用的单帧和识别时用的是同一帧
        for t, w in ((1.2, 25), (2.0, 33), (0.3, 9)):
            self.assertLessEqual(abs(index_of(video.read_frame(info, t)) - w), 1)

    def test_steady_frame_rate_keeps_the_simple_path(self):
        write_mp4(self.path, [k / 30 for k in range(45)])
        self.assertIsNone(video.open_video(self.path).stamps)

    def test_music_that_starts_later_than_the_picture_is_shifted(self):
        write_mp4(self.path, [k / 30 for k in range(45)], tone_from=0.5)
        data = np.abs(audio.pcm(self.path)[:, 0].astype(int))
        self.assertAlmostEqual(int(np.argmax(data > 3000)) / audio.PLAY_RATE, 0.5, delta=0.04)


class UploadsAndArchiveTests(unittest.TestCase):
    def test_damaged_archive_is_a_client_error(self):
        good = session_archive.pack("x", (4, 4), b"png", [{"a": np.arange(2000.0)}], 1.0)
        self.assertEqual(session_archive.unpack(good)["name"], "x")
        broken = bytearray(good)
        broken[len(good) // 3: len(good) // 3 + 40] = b"\xff" * 40
        for data in (b"", b"PK\x03\x04junk", good[:200], good[:-30], bytes(broken)):
            with self.assertRaises(ValueError):
                session_archive.unpack(data)

    def test_only_old_leftover_uploads_are_removed(self):
        with tempfile.TemporaryDirectory() as d:
            old, fresh, used, other = (Path(d) / n for n in ("0123456789ab.mp4", "aaaaaaaaaaaa.mp4", "bbbbbbbbbbbb.mp4", "我的视频.mp4"))
            for p in (old, fresh, used, other):
                p.write_bytes(b"x")
            for p in (old, used, other):
                os.utime(p, (time.time() - 3 * 86400,) * 2)
            with patch.object(service, "VIDEO_DIR", Path(d)), patch.object(service, "_videos", {used.stem: {}}):
                service._sweep_videos()
            self.assertEqual([p.exists() for p in (old, fresh, used, other)], [False, True, True, True])


if __name__ == "__main__":
    unittest.main()
