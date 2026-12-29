from pathlib import Path
import sys
import zipfile

root = Path(__file__).resolve().parents[1]
build = root / "build/windows"
payload = Path(sys.argv[1])
suffixes = (root / "Sources/Search/public_suffix_list.dat").read_bytes()
for rid, machine in [("win-x64", 0x8664), ("win-arm64", 0xAA64)]:
    folder = payload / rid
    with zipfile.ZipFile(build / f"Search-{rid}.update") as update:
        assert sorted(update.namelist()) == sorted(item.name for item in folder.iterdir()), rid
        for item in folder.iterdir():
            assert update.read(item.name) == item.read_bytes(), (rid, item.name)
    for name in ("Search.exe", "Search.dll", "Search.Core.dll", "Search.deps.json",
                 "Search.runtimeconfig.json", "WebView2Loader.dll", "Microsoft.Web.WebView2.Core.dll",
                 "Microsoft.Web.WebView2.Wpf.dll", "Microsoft.Windows.SDK.NET.dll",
                 "WinRT.Runtime.dll", "LICENSE", "README.md"):
        assert (folder / name).is_file(), (rid, name)
    assert not list(folder.glob("*.html")), rid
    app = (folder / "Search.dll").read_bytes()
    for marker in (b"SmokeTest", b"FrameBench", b"Search.Windows.FieldFixtures."):
        assert marker not in app, (rid, marker)
    assert suffixes and suffixes in (folder / "Search.Core.dll").read_bytes(), rid
    for name in ("Search.exe", "WebView2Loader.dll"):
        image = (folder / name).read_bytes()
        pe = int.from_bytes(image[60:64], "little")
        assert image[pe:pe+4] == b"PE\0\0", (rid, name)
        assert int.from_bytes(image[pe+4:pe+6], "little") == machine, (rid, name)

installer = build / "SearchInstall.exe"
assert 0 < installer.stat().st_size <= 9_500_000, "Installer exceeds 9.5 MB"
