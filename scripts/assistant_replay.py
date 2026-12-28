"""Replay local assistant fixtures without enabling the unreleased add-on.

Run python scripts/assistant_replay.py stream <wire> <file> to decode an
event stream, or offer <feed> <artifact> to check an engine file against
a previously authenticated appcast. Nothing here opens a connection.
"""
import argparse
import hashlib
import json
import re
from dataclasses import dataclass
from pathlib import Path
from urllib.parse import parse_qs, urlsplit


def text_delta(wire, event):
    """Return user-visible answer fragments only."""
    if not isinstance(event, dict):
        return ""
    if wire == "openai":
        choices = event.get("choices")
        if not isinstance(choices, list) or not choices or not isinstance(choices[0], dict):
            return ""
        delta = choices[0].get("delta")
        value = delta.get("content") if isinstance(delta, dict) else None
        return value if isinstance(value, str) else ""
    if wire == "anthropic":
        delta = event.get("delta")
        if event.get("type") == "content_block_delta" and isinstance(delta, dict) and delta.get("type") == "text_delta":
            value = delta.get("text")
            return value if isinstance(value, str) else ""
        return ""
    if wire == "gemini":
        candidates = event.get("candidates")
        if not isinstance(candidates, list) or not candidates or not isinstance(candidates[0], dict):
            return ""
        content = candidates[0].get("content")
        parts = content.get("parts") if isinstance(content, dict) else None
        if not isinstance(parts, list):
            return ""
        return "".join(p["text"] for p in parts if isinstance(p, dict) and
                       isinstance(p.get("text"), str) and p.get("thought") is not True)
    raise ValueError("Unknown event stream format")


def replay(lines, wire):
    data = []
    for line in lines:
        if line.startswith("data:"):
            data.append(line[5:].lstrip(" "))
        elif not line.strip() and data:
            payload = "".join(data).strip()
            data.clear()
            if payload == "[DONE]":
                return
            yield text_delta(wire, json.loads(payload))
    if data:
        payload = "".join(data).strip()
        if payload != "[DONE]":
            yield text_delta(wire, json.loads(payload))


def secure_url(url):
    address = urlsplit(url)
    return bool(address.scheme == "https" and address.hostname and address.username is None
                and address.password is None and address.port in (None, 443))


def check_engine(feed, artifact):
    """Validate metadata and bytes without loading or installing executable code."""
    offer = feed["ai"]["engine"]
    size = offer["size"]
    version = offer["version"]
    if (type(size) is not int or not 0 < size < 64 << 20 or
            not (type(version) is int or isinstance(version, str) and re.fullmatch(r"[0-9]+", version)) or
            not secure_url(offer["url"]) or not re.fullmatch(r"[a-fA-F0-9]{64}", offer["sha256"])):
        raise ValueError("Malformed engine offer")
    if artifact.is_symlink() or not artifact.is_file() or artifact.stat().st_size != size:
        raise ValueError("Engine size or type mismatch")
    with artifact.open("rb") as stream:
        digest = hashlib.sha256()
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
        actual = digest.hexdigest()
    if actual != offer["sha256"].lower():
        raise ValueError("Engine digest mismatch")
    return int(version)


@dataclass
class SignInReplay:
    """Replay the one-use decision, without storing or returning the callback code."""
    tab: str
    started: int
    pending: bool = True

    def visit(self, tab, main_frame, previous, url, now):
        callback = urlsplit(url)
        if (not self.pending or not main_frame or tab != self.tab or not secure_url(url) or
                callback.hostname != "officecommun.com" or callback.path != "/search/ai/callback"):
            return "ignore"
        self.pending = False
        codes = parse_qs(callback.query, keep_blank_values=True).get("code", [])
        if (not 0 <= now - self.started < 600 or not secure_url(previous) or
                urlsplit(previous).hostname != "openrouter.ai" or len(codes) != 1 or not 0 < len(codes[0]) < 1024):
            return "reject"
        return "accept"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_subparsers(dest="mode", required=True)
    stream = modes.add_parser("stream")
    stream.add_argument("wire", choices=["openai", "anthropic", "gemini"])
    stream.add_argument("events", type=Path)
    offer = modes.add_parser("offer")
    offer.add_argument("feed", type=Path)
    offer.add_argument("artifact", type=Path)
    flow = modes.add_parser("callbacks", help="Replay a synthetic JSON navigation trace")
    flow.add_argument("trace", type=Path)
    args = parser.parse_args()
    if args.mode == "stream":
        with args.events.open(encoding="utf-8") as lines:
            print("".join(replay(lines, args.wire)))
    elif args.mode == "offer":
        print(check_engine(json.loads(args.feed.read_text(encoding="utf-8")), args.artifact))
    else:
        trace = json.loads(args.trace.read_text(encoding="utf-8"))
        replay_flow = SignInReplay(trace["tab"], trace["started"])
        for event in trace["visits"]:
            print(replay_flow.visit(**event))


if __name__ == "__main__":
    main()
