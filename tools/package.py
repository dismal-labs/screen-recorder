#!/usr/bin/env python3
"""
Builds the release archives into artifacts/release:
  ScreenRecorder-<version>-win-x64-{standalone,small-needs-dotnet10}.zip
  ScreenRecorder-<version>-linux-x64.tar.gz
The version comes from the git tag, so tag first. Runs on Windows, Linux or macOS; needs the .NET 10 SDK.
"""
import os
import shutil
import subprocess
import sys
import tarfile
import tempfile
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, "artifacts", "release")
WINDOWS = "net10.0-windows10.0.22621.0"
# label: (runtime, target framework of the app, publish arguments)
FLAVOURS = {
    "win-x64-standalone": ("win-x64", WINDOWS, ["--self-contained", "true", "-p:IncludeNativeLibrariesForSelfExtract=true"]),
    "win-x64-small-needs-dotnet10": ("win-x64", WINDOWS, ["--self-contained", "false"]),
    "linux-x64": ("linux-x64", "net10.0", ["--self-contained", "true", "-p:IncludeNativeLibrariesForSelfExtract=true"]),
}
DOCS = ["README.md", "CHANGELOG.md", "GETTING-STARTED.txt"]
PLUGIN = ["ScreenRecorderCursor.fuse", "Cursor Overlay.setting", "ScreenRecorder Sync Cursor.py", "ScreenRecorder Add Transcript.py", "ScreenRecorder Fusion Cursor.lua", "install.ps1", "README.md"]
LINUX_MENU = ["ScreenRecorder.svg", "ScreenRecorder.png", "add-to-menu.sh"]


def version():
    return subprocess.run(["dotnet", "msbuild", os.path.join(ROOT, "src", "ScreenRecorder.Core"), "-restore", "-t:MinVer",
                           "-getProperty:MinVerVersion"], check=True, capture_output=True, text=True).stdout.strip()


def tar_entry(info):
    """Same owner and modes whatever system this runs on (Windows has no executable bit)."""
    info.uid = info.gid = 0
    info.uname = info.gname = ""
    executable = info.isdir() or os.path.basename(info.name) in ("ScreenRecorder", "cursor-overlay", "add-to-menu.sh")
    info.mode = 0o755 if executable else 0o644
    return info


def archive(stage, label, top):
    if label.startswith("win"):
        path = os.path.join(OUT, f"{top}-{label}.zip")
        with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
            for folder, _, files in os.walk(stage):
                for f in sorted(files):
                    full = os.path.join(folder, f)
                    z.write(full, os.path.join(top, os.path.relpath(full, stage)))
    else:
        path = os.path.join(OUT, f"{top}-{label}.tar.gz")
        with tarfile.open(path, "w:gz") as t:
            t.add(stage, top, filter=tar_entry)
    return path


def main():
    v = version()
    if not v:
        sys.exit("could not read the version from git")
    dirty = subprocess.run(["git", "status", "--porcelain"], cwd=ROOT, capture_output=True, text=True).stdout.strip()
    if dirty:
        print("warning: uncommitted changes; the commit shown in the app won't match this build", file=sys.stderr)
    if "-" in v:
        print(f"warning: this commit has no release tag; building pre-release {v}", file=sys.stderr)
    os.makedirs(OUT, exist_ok=True)
    for label, (runtime, framework, args) in FLAVOURS.items():
        with tempfile.TemporaryDirectory() as stage:
            for project in ("ScreenRecorder.App", "ScreenRecorder.Overlay"):
                subprocess.run(["dotnet", "publish", os.path.join(ROOT, "src", project), "-c", "Release", "-r", runtime,
                                *(["-f", framework] if project == "ScreenRecorder.App" else []),
                                "-p:PublishSingleFile=true", "-p:DebugType=none", "-v", "quiet", "--nologo", *args, "-o", stage], check=True)
            # The Skia and HarfBuzz packages add 100 MB of native debug symbols, which DebugType doesn't cover.
            for f in os.listdir(stage):
                if f.endswith(".pdb"):
                    os.remove(os.path.join(stage, f))
            os.makedirs(os.path.join(stage, "resolve"))
            for f in DOCS:
                shutil.copy(os.path.join(ROOT, f), stage)
            if runtime.startswith("linux"):
                for f in LINUX_MENU:
                    shutil.copy(os.path.join(ROOT, "assets", f), stage)
            for f in PLUGIN:
                shutil.copy(os.path.join(ROOT, "resolve", f), os.path.join(stage, "resolve"))
            path = archive(stage, label, f"ScreenRecorder-{v}")
            print(f"{path}  ({os.path.getsize(path) / 1048576:.1f} MB)")


if __name__ == "__main__":
    main()
