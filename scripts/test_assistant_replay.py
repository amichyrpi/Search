import hashlib
import tempfile
import unittest
from pathlib import Path

from assistant_replay import SignInReplay, check_engine, replay, text_delta


class AssistantReplayTests(unittest.TestCase):
    def test_visible_parts(self):
        events = ['data: {"choices":[{"delta":{"content":"yes"}}]}\n', '\n',
                  'data: [DONE]\n', '\n', 'data: invalid\n']
        self.assertEqual(list(replay(events, "openai")), ["yes"])
        self.assertEqual(text_delta("anthropic", {"type": "content_block_delta",
                         "delta": {"type": "text_delta", "text": "OK"}}), "OK")
        parts = [{"thought": True, "text": "ignored"}, {"text": "visible"}]
        self.assertEqual(text_delta("gemini", {"candidates": [{"content": {"parts": parts}}]}), "visible")

    def test_one_use(self):
        flow = SignInReplay("current", 5)
        sender = "https://openrouter.ai/"
        url = "https://officecommun.com/search/ai/callback?code=fixture"
        self.assertEqual(flow.visit("other", True, sender, url, 6), "ignore")
        self.assertEqual(flow.visit("current", False, sender, url, 6), "ignore")
        self.assertEqual(flow.visit("current", True, sender, url, 604), "accept")
        self.assertEqual(flow.visit("current", True, sender, url, 604), "ignore")
        self.assertEqual(SignInReplay("current", 5).visit("current", True, sender, url, 605), "reject")
        self.assertEqual(SignInReplay("current", 5).visit("current", True, "https://example.test", url, 6), "reject")

    def test_local_offer(self):
        with tempfile.TemporaryDirectory() as tmp:
            artifact = Path(tmp) / "fixture"
            artifact.write_bytes(b"fixture")
            entry = dict(version="14", size=7, sha256=hashlib.sha256(b"fixture").hexdigest(), url="https://example.test/engine")
            feed = {"ai": {"engine": entry}}
            self.assertEqual(check_engine(feed, artifact), 14)
            artifact.write_bytes(b"changed")
            with self.assertRaises(ValueError):
                check_engine(feed, artifact)
            entry["size"] = 64 << 20
            with self.assertRaises(ValueError):
                check_engine(feed, artifact)


if __name__ == "__main__":
    unittest.main()
