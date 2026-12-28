"""Optional second signature for a Windows release feed. Requires cryptography >=50.

The Windows package signature is still required. This tool runs only on a
release machine. It never writes private keys or modifies a release archive.
Use a protected build secret containing an ML-DSA-65 seed on standard input.
"""
import argparse
import base64
import sys
from pathlib import Path

from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives.asymmetric.mldsa import MLDSA65PrivateKey, MLDSA65PublicKey

CONTEXT = b"com.officecommun.search.appcast"


def verify(data, signature, keys):
    # Parse every configured key before accepting either signature.
    if not keys:
        raise ValueError("A trusted public key is required")
    trusted = [MLDSA65PublicKey.from_public_bytes(base64.b64decode(raw, validate=True)) for raw in keys]
    for key in trusted:
        try:
            key.verify(signature, data, context=CONTEXT)
            return
        except InvalidSignature:
            continue
    raise InvalidSignature("Release feed signature does not match")


def sign(data, seed, public):
    key = MLDSA65PrivateKey.from_seed_bytes(base64.b64decode(seed, validate=True))
    signature = key.sign(data, context=CONTEXT)
    verify(data, signature, [public])
    return signature


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["sign", "verify"])
    parser.add_argument("feed", type=Path)
    parser.add_argument("signature", type=Path)
    parser.add_argument("public", help="Base64 encoded raw ML-DSA-65 public key")
    parser.add_argument("--backup", help="Alternate trusted public key for verification")
    args = parser.parse_args()
    if args.feed.is_symlink() or args.signature.is_symlink():
        parser.error("Links are not accepted")
    data = args.feed.read_bytes()
    if args.action == "sign":
        if args.backup is not None:
            parser.error("Use a single public key when signing")
        signature = sign(data, sys.stdin.buffer.read(256).strip(), args.public)
        with args.signature.open("xb") as output:
            output.write(signature)
    else:
        keys = [args.public]
        if args.backup is not None:
            keys.append(args.backup)
        verify(data, args.signature.read_bytes(), keys)


if __name__ == "__main__":
    try:
        main()
    except (InvalidSignature, ValueError, OSError) as exc:
        sys.exit(f"Feed signing check failed: {exc}")
