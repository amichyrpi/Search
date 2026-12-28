"""Release-tool tests. The generated keys never leave this process."""
import base64
import unittest

from windows_feed_signature import InvalidSignature, MLDSA65PrivateKey, sign, verify


class ReleaseFeedTests(unittest.TestCase):
    def setUp(self):
        self.feed = b'{"version":"1.0.30"}'
        self.key = MLDSA65PrivateKey.generate()
        self.seed = base64.b64encode(self.key.private_bytes_raw())
        self.public = base64.b64encode(self.key.public_key().public_bytes_raw())
        self.other = base64.b64encode(MLDSA65PrivateKey.generate().public_key().public_bytes_raw())

    def test_primary_and_backup(self):
        signature = sign(self.feed, self.seed, self.public)
        verify(self.feed, signature, [self.public])
        verify(self.feed, signature, [self.other, self.public])
        with self.assertRaises(ValueError):
            verify(self.feed, signature, [b"bad", self.public])

    def test_context_message_and_key_binding(self):
        signature = sign(self.feed, self.seed, self.public)
        with self.assertRaises(InvalidSignature):
            sign(self.feed, self.seed, self.other)
        for data, sig, keys in [
            (self.feed + b" ", signature, [self.other, self.public]),
            (self.feed, self.key.sign(self.feed), [self.public]),
            (self.feed, signature, [self.other]),
            (self.feed, b"broken", [self.public]),
        ]:
            with self.assertRaises(InvalidSignature):
                verify(data, sig, keys)


if __name__ == "__main__":
    unittest.main()
