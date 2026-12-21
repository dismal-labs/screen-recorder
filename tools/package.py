#!/usr/bin/env python3
"""
Builds the release zips: artifacts/release/ScreenRecorder-<version>-win-x64-{standalone,small-needs-dotnet10}.zip
The version comes from Directory.Build.props. Runs on Windows, Linux or macOS; needs the .NET 10 SDK.
"""
import os
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, "artifacts", "release")
FLAVOURS = {
    "standalone": ["--self-contained", "true", "-p:IncludeNativeLibrariesForSelfExtract=true"],
    "small-needs-dotnet10": ["--self-contained", "false"],
}
DOCS = ["README.md", "CHANGELOG.md", "GETTING-STARTED.txt"]
PLUGIN = ["ScreenRecorderCursor.fuse", "Cursor Overlay.setting", "ScreenRecorder Sync Cursor.py", "ScreenRecorder Add Transcript.py", "ScreenRecorder Circle Cameras.lua",
          "install.ps1", "README.md"]


def version():
    return ET.parse(os.path.join(ROOT, "Directory.Build.props")).getroot().findtext(".//Version").strip()


def main():
    v = version()
    dirty = subprocess.run(["git", "status", "--porcelain"], cwd=ROOT, capture_output=True, text=True).stdout.strip()
    if dirty:
        print("warning: uncommitted changes; the commit shown in the app won't match this build", file=sys.stderr)
    os.makedirs(OUT, exist_ok=True)
    for label, args in FLAVOURS.items():
        with tempfile.TemporaryDirectory() as stage:
            for project in ("ScreenRecorder.App", "ScreenRecorder.Overlay"):
                subprocess.run(["dotnet", "publish", os.path.join(ROOT, "src", project), "-c", "Release", "-r", "win-x64",
                                *(["-f", "net10.0-windows10.0.22621.0"] if project == "ScreenRecorder.App" else []),
                                "-p:PublishSingleFile=true", "-p:DebugType=none", "-v", "quiet", "--nologo", *args, "-o", stage], check=True)
            os.makedirs(os.path.join(stage, "resolve"))
            for f in DOCS:
                shutil.copy(os.path.join(ROOT, f), stage)
            for f in PLUGIN:
                shutil.copy(os.path.join(ROOT, "resolve", f), os.path.join(stage, "resolve"))
            path = os.path.join(OUT, f"ScreenRecorder-{v}-win-x64-{label}.zip")
            with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
                for folder, _, files in os.walk(stage):
                    for f in sorted(files):
                        full = os.path.join(folder, f)
                        z.write(full, os.path.join(f"ScreenRecorder-{v}", os.path.relpath(full, stage)))
            print(f"{path}  ({os.path.getsize(path) / 1048576:.1f} MB)")


if __name__ == "__main__":
    main()
