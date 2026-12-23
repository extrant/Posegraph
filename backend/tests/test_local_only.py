"""浏览器里的网页不能调本机后端；插件和脚本照常（不需要模型文件）。"""
import sys
import unittest
from pathlib import Path

from fastapi.testclient import TestClient

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
from posegraph import app as service


class LocalOnlyTests(unittest.TestCase):
    def setUp(self):
        self.client = TestClient(service.app)   # 不进 with：不触发启动时的加载

    def test_plugin_and_scripts_are_accepted(self):
        self.assertEqual(self.client.get("/health").status_code, 200)
        self.assertEqual(self.client.get("/health", headers={"Accept-Language": "zh"}).status_code, 200)

    def test_typing_the_address_still_works(self):
        self.assertEqual(self.client.get("/health", headers={"Sec-Fetch-Site": "none"}).status_code, 200)

    def test_web_pages_are_rejected(self):
        for headers in ({"Origin": "https://example.com"}, {"Origin": "null"}, {"Origin": "http://127.0.0.1:42430"},
                        {"Sec-Fetch-Site": "cross-site"}, {"Sec-Fetch-Site": "same-site"}):
            with self.subTest(headers=headers):
                self.assertEqual(self.client.get("/health", headers=headers).status_code, 403)
        self.assertEqual(self.client.post("/detect", content=b"x", headers={"Origin": "https://example.com"}).status_code, 403)
        self.assertEqual(self.client.options("/health", headers={"Origin": "https://example.com",
                                                                 "Access-Control-Request-Method": "POST"}).status_code, 403)


if __name__ == "__main__":
    unittest.main()
