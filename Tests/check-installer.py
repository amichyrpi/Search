from pathlib import Path
import json
import sys
import zipfile

root = Path(__file__).resolve().parents[1]
build = root / "build/windows"
payload = Path(sys.argv[1]) if len(sys.argv) > 1 else build / "installer/current"
suffixes = (root / "Sources/Search/public_suffix_list.dat").read_bytes()
versions = set()
for rid, machine in [("win-x64", 0x8664), ("win-arm64", 0xAA64)]:
    folder = payload / rid
    deps = json.loads((folder / "Search.deps.json").read_bytes())
    assert deps["runtimeTarget"]["name"].endswith("/" + rid)
    version, = [name.split("/")[1] for name in deps["libraries"] if name.startswith("Search/")]
    versions.add(version)
    archive = build / f"Search-{version}-{rid}.zip"
    assert archive.read_bytes() == (build / f"Search-{rid}.update").read_bytes(), rid
    with zipfile.ZipFile(archive) as update:
        assert sorted(update.namelist()) == sorted(item.name for item in folder.iterdir()), rid
        for item in folder.iterdir():
            assert update.read(item.name) == item.read_bytes(), (rid, item.name)
    assert {item.name for item in folder.iterdir()} == {
        "Search.exe", "Search.dll", "Search.Core.dll", "Search.deps.json", "Search.runtimeconfig.json",
        "WebView2Loader.dll", "Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.Wpf.dll",
        "Microsoft.Web.WebView2.WinForms.dll", "Microsoft.Windows.SDK.NET.dll",
        "WinRT.Runtime.dll", "LICENSE", "README.md",
    }, rid
    with zipfile.ZipFile(build / f"Search-{version}-{rid}-PDB.zip") as symbols:
        assert sorted(symbols.namelist()) == ["Search.Core.pdb", "Search.pdb"]
        for name in symbols.namelist():
            pdb = symbols.read(name)
            assert pdb.startswith(b"BSJB"), (rid, name)
            # The portable PDB's #Pdb stream starts with the content ID. Its GUID
            # must match the CodeView record in the exact DLL shipped to users.
            header = pdb.index(b"#Pdb\0", 0, 256)
            offset = int.from_bytes(pdb[header-8:header-4], "little")
            guid = pdb[offset:offset+16]
            dll = (folder / name).with_suffix(".dll").read_bytes()
            assert len(guid) == 16 and b"RSDS" + guid in dll, (rid, name)
    app = (folder / "Search.dll").read_bytes()
    for marker in (b"SmokeTest", b"FrameBench", b"Search.Windows.FieldFixtures."):
        assert marker not in app, (rid, marker)
    assert suffixes and suffixes in (folder / "Search.Core.dll").read_bytes(), rid
    for name in ("Search.exe", "WebView2Loader.dll"):
        image = (folder / name).read_bytes()
        pe = int.from_bytes(image[60:64], "little")
        assert image[pe:pe+4] == b"PE\0\0", (rid, name)
        assert int.from_bytes(image[pe+4:pe+6], "little") == machine, (rid, name)

expected_version = (root / "VERSION").read_text(encoding="utf-8").strip()
assert versions == {expected_version}, f"Expected Search {expected_version}, found {versions}"
installers = {"SearchInstall-x64.exe", "SearchInstall-arm64.exe"}
assert {item.name for item in build.glob("SearchInstall*.exe")} == installers, "Unexpected installer set"
for name in installers:
    installer = build / name
    assert 0 < installer.stat().st_size <= 9_500_000, f"Empty or oversized {name}"
    with installer.open("rb") as stream:
        assert stream.read(2) == b"MZ", name
print("Verified both Windows packages, update contents, matching symbols and installer sizes.")
