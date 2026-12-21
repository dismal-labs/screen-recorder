#!/usr/bin/env python3
"""
Builds the release archives into artifacts/release:
  ScreenRecorder-<version>-win-x64-{standalone,small-needs-dotnet10}.zip
  ScreenRecorder-<version>-linux-x64.tar.gz
and the installers, each updated the way its system updates software:
  Windows: ScreenRecorder-win-Setup.exe (Velopack: per-user install, in Apps and features, updates itself in place),
           with ScreenRecorder-<version>-full.nupkg and releases.win.json, the feed the installed app reads
  Linux:   screenrecorder_<version>_amd64.deb and screenrecorder-<version>-1.x86_64.rpm: install to /opt/screenrecorder;
           the app hands newer ones to apt, dnf or zypper (needs dpkg-deb and rpmbuild)
  macOS:   only when run on a Mac (vpk needs Apple's tools): ScreenRecorder-osx-<arch>-Setup.pkg, which installs
           ScreenRecorder.app in /Applications, plus its .nupkg and releases.osx-<arch>.json. Set SIGN_APP_IDENTITY,
           SIGN_INSTALL_IDENTITY and NOTARY_PROFILE to sign and notarize, or Gatekeeper blocks it.
Upload all of them to the GitHub release; the script prints the command.
The version comes from the git tag, so tag first. Runs on Windows, Linux or macOS; needs the .NET 10 SDK.
--no-installers builds only the archives.
"""
import os
import re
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
MAC_RUNTIMES = ["osx-arm64", "osx-x64"]
# The app looks for updates in the releases of this repository (UpdateRepository in ScreenRecorder.App.csproj).
REPO = os.environ.get("SCREENRECORDER_RELEASES_REPO", "https://github.com/dismal-labs/screen-recorder")
DOWNLOADS = """
**Downloads**
- `ScreenRecorder-win-Setup.exe`: Windows installer. Installs for this user only and keeps ScreenRecorder up to date.
- `screenrecorder_…_amd64.deb` (Debian, Ubuntu) and `screenrecorder-…x86_64.rpm` (Fedora, openSUSE): Linux packages. ScreenRecorder offers new versions and installs them with your package manager.
- `win-x64-standalone.zip`: Windows, nothing else needed, no automatic updates.
- `win-x64-small-needs-dotnet10.zip`: Windows, needs the .NET 10 Runtime, no automatic updates.
- `linux-x64.tar.gz`: Linux, no automatic updates.
- The `.nupkg` and `.json` files are what the installed app updates from.

The builds aren't code-signed.
"""
DOCS = ["README.md", "CHANGELOG.md", "GETTING-STARTED.txt"]
PLUGIN = ["ScreenRecorderCursor.fuse", "Cursor Overlay.setting", "ScreenRecorder Sync Cursor.py", "ScreenRecorder Add Transcript.py", "install.ps1", "README.md"]
LINUX_MENU = ["ScreenRecorder.svg", "ScreenRecorder.png", "add-to-menu.sh"]


def version():
    return subprocess.run(["dotnet", "msbuild", os.path.join(ROOT, "src", "ScreenRecorder.Core"), "-restore", "-t:MinVer",
                           "-getProperty:MinVerVersion"], check=True, capture_output=True, text=True).stdout.strip()


def release_notes(v):
    """This version's section of the changelog; a pre-release gets the Unreleased one."""
    text = open(os.path.join(ROOT, "CHANGELOG.md"), encoding="utf-8").read()
    heading = "Unreleased" if "-" in v else re.escape(v)
    m = re.search(rf"^## {heading}\s*$(.*?)(?=^## |\Z)", text, re.M | re.S)
    return m.group(1).strip() if m else ""


def github_token():
    token = os.environ.get("GITHUB_TOKEN") or os.environ.get("GH_TOKEN")
    if token:
        return token
    try:
        return subprocess.run(["gh", "auth", "token"], capture_output=True, text=True, check=True).stdout.strip() or None
    except (OSError, subprocess.CalledProcessError):
        return None


def vpk(*args):
    subprocess.run(["dotnet", "tool", "run", "vpk", "--", *args], cwd=ROOT, check=True)


def velopack(target, channel, pack_dir, v, notes, exe, icon, extra=()):
    """A Velopack installer and update package. The previous release's package, if any, adds a small delta update."""
    token = github_token()
    try:
        vpk(f"[{target}]", "download", "github", "--repoUrl", REPO, "--channel", channel, "-o", OUT, *(["--token", token] if token else []))
    except subprocess.CalledProcessError:
        print(f"note: no earlier {channel} package from {REPO}; this release has full updates only", file=sys.stderr)
    vpk(f"[{target}]", "pack", "--packId", "ScreenRecorder", "--packVersion", v, "--packDir", pack_dir, "--packTitle", "ScreenRecorder",
        "--packAuthors", "Dismal Labs", "--mainExe", exe, "--icon", os.path.join(ROOT, "assets", icon), "--channel", channel,
        "--releaseNotes", notes, "--outputDir", OUT, *extra)


def build_windows_installer(stage, v, notes):
    velopack("win", "win", stage, v, notes, "ScreenRecorder.exe", "ScreenRecorder.ico", ["--noPortable", "--runtime", "win-x64"])


def build_mac_installers(v, notes):
    """Builds ScreenRecorder.app with publish.sh, then the .pkg that installs it in /Applications."""
    sign = [*(["--signAppIdentity", os.environ["SIGN_APP_IDENTITY"]] if os.environ.get("SIGN_APP_IDENTITY") else []),
            *(["--signInstallIdentity", os.environ["SIGN_INSTALL_IDENTITY"]] if os.environ.get("SIGN_INSTALL_IDENTITY") else []),
            *(["--notaryProfile", os.environ["NOTARY_PROFILE"]] if os.environ.get("NOTARY_PROFILE") else [])]
    if not sign:
        print("warning: unsigned macOS installer: Gatekeeper will refuse to open it (see the docstring)", file=sys.stderr)
    for runtime in MAC_RUNTIMES:
        subprocess.run([os.path.join(ROOT, "publish.sh"), runtime], cwd=ROOT, check=True)
        built = os.path.join(ROOT, "artifacts", runtime)
        app = os.path.join(built, "ScreenRecorder.app")
        shutil.copy(os.path.join(built, "cursor-overlay"), os.path.join(app, "Contents", "MacOS"))
        velopack("osx", runtime, app, v, notes, "ScreenRecorder", "ScreenRecorder.icns", ["--runtime", runtime, *sign])


# The libraries the app loads (see the platform backend) and .NET's ICU. ffmpeg is needed for cameras on Linux.
DEB_DEPENDS = ("libc6, ca-certificates, libgomp1, libfontconfig1, libx11-6, libxext6, libxfixes3, libxcomposite1, libxrandr2, libxi6, libpulse0, "
               "libicu78 | libicu77 | libicu76 | libicu75 | libicu74 | libicu72 | libicu71 | libicu70")
DEB_RECOMMENDS = "ffmpeg, libpipewire-0.3-0t64 | libpipewire-0.3-0"
RPM_REQUIRES = ["ca-certificates", "libgomp.so.1()(64bit)", "libfontconfig.so.1()(64bit)", "libX11.so.6()(64bit)", "libXext.so.6()(64bit)",
                "libXfixes.so.3()(64bit)", "libXcomposite.so.1()(64bit)", "libXrandr.so.2()(64bit)", "libXi.so.6()(64bit)",
                "libpulse.so.0()(64bit)"]
RPM_RECOMMENDS = ["libicu", "(ffmpeg or ffmpeg-free)", "libpipewire-0.3.so.0()(64bit)"]
SUMMARY = "Records the screen, cameras, audio and mouse as separate, time-aligned tracks"
DESKTOP = """[Desktop Entry]
Type=Application
Name=ScreenRecorder
Comment=%s
Exec=/opt/screenrecorder/ScreenRecorder
Icon=screenrecorder
Categories=AudioVideo;Video;Recorder;
StartupWMClass=ScreenRecorder
""" % SUMMARY


def linux_tree(stage, root):
    """/opt/screenrecorder, the screenrecorder command, the menu entry and the icons, as both packages install them."""
    opt = os.path.join(root, "opt", "screenrecorder")
    shutil.copytree(stage, opt, ignore=shutil.ignore_patterns(*LINUX_MENU))  # the package does what add-to-menu.sh does
    os.makedirs(os.path.join(root, "usr", "bin"))
    os.symlink("../../opt/screenrecorder/ScreenRecorder", os.path.join(root, "usr", "bin", "screenrecorder"))
    for path, content in [("usr/share/applications/screenrecorder.desktop", DESKTOP.encode()),
                          ("usr/share/icons/hicolor/scalable/apps/screenrecorder.svg", open(os.path.join(ROOT, "assets", "ScreenRecorder.svg"), "rb").read()),
                          ("usr/share/icons/hicolor/512x512/apps/screenrecorder.png", open(os.path.join(ROOT, "assets", "ScreenRecorder.png"), "rb").read())]:
        full = os.path.join(root, path)
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "wb") as f:
            f.write(content)
    for folder, dirs, files in os.walk(root):
        os.chmod(folder, 0o755)
        for f in files:
            full = os.path.join(folder, f)
            if not os.path.islink(full):
                os.chmod(full, 0o755 if f in ("ScreenRecorder", "cursor-overlay") else 0o644)
    return [p for p in ("opt/screenrecorder", "usr/bin/screenrecorder", "usr/share/applications/screenrecorder.desktop",
                        "usr/share/icons/hicolor/scalable/apps/screenrecorder.svg", "usr/share/icons/hicolor/512x512/apps/screenrecorder.png")]


def build_linux_packages(stage, v):
    # A pre-release sorts before its release with ~ (0.5.0~alpha.1 < 0.5.0), in both dpkg and rpm.
    pkg_version = v.replace("-", "~")
    with tempfile.TemporaryDirectory() as work:
        root = os.path.join(work, "root")
        files = linux_tree(stage, root)
        size_kb = sum(os.path.getsize(os.path.join(d, f)) for d, _, fs in os.walk(root) for f in fs
                      if not os.path.islink(os.path.join(d, f))) // 1024
        os.makedirs(os.path.join(root, "DEBIAN"))
        with open(os.path.join(root, "DEBIAN", "control"), "w") as f:
            f.write(f"""Package: screenrecorder
Version: {pkg_version}
Architecture: amd64
Maintainer: Dismal Labs <{REPO}>
Installed-Size: {size_kb}
Depends: {DEB_DEPENDS}
Recommends: {DEB_RECOMMENDS}
Section: video
Priority: optional
Homepage: {REPO}
Description: {SUMMARY}
 Screen, cameras, microphones, system audio and the mouse are recorded as separate
 files on one clock, with timecode, for editing in DaVinci Resolve and others.
""")
        deb = os.path.join(OUT, f"screenrecorder_{pkg_version}_amd64.deb")
        subprocess.run(["dpkg-deb", "--root-owner-group", "-Zxz", "--build", root, deb], check=True, stdout=subprocess.DEVNULL)
        shutil.rmtree(os.path.join(root, "DEBIAN"))

        spec = os.path.join(work, "screenrecorder.spec")
        with open(spec, "w") as f:
            f.write(f"""Name: screenrecorder
Version: {pkg_version}
Release: 1
Summary: {SUMMARY}
License: Proprietary
URL: {REPO}
BuildArch: x86_64
AutoReqProv: no
{chr(10).join("Requires: " + r for r in RPM_REQUIRES)}
{chr(10).join("Recommends: " + r for r in RPM_RECOMMENDS)}
# The executables are single-file .NET bundles: stripping them would break them.
%global debug_package %{{nil}}
%global __os_install_post %{{nil}}

%description
Screen, cameras, microphones, system audio and the mouse are recorded as separate
files on one clock, with timecode, for editing in DaVinci Resolve and others.

%install
cp -a {root}/. %{{buildroot}}/

%files
{chr(10).join("/" + p for p in files)}
""")
        subprocess.run(["rpmbuild", "-bb", spec, "--quiet", "--define", f"_topdir {os.path.join(work, 'rpm')}", "--define", f"_rpmdir {OUT}",
                        "--define", f"_dbpath {os.path.join(work, 'rpmdb')}",
                        "--define", "_build_name_fmt %%{NAME}-%%{VERSION}-%%{RELEASE}.%%{ARCH}.rpm"], check=True)
    for f in (deb, os.path.join(OUT, f"screenrecorder-{pkg_version}-1.x86_64.rpm")):
        print(f"{f}  ({os.path.getsize(f) / 1048576:.1f} MB)")


def release_files(v, archives):
    """What to upload for version v: the archives, the installers, this version's packages and the update feeds."""
    pv = re.escape(v.replace("-", "~"))
    ours = re.compile(rf"^(ScreenRecorder-win-Setup\.exe|ScreenRecorder-osx-(arm64|x64)-Setup\.pkg"
                      rf"|ScreenRecorder-{re.escape(v)}(-osx-(arm64|x64))?-(full|delta)\.nupkg"
                      rf"|screenrecorder_{pv}_amd64\.deb|screenrecorder-{pv}-1\.x86_64\.rpm"
                      r"|releases\.(win|osx-arm64|osx-x64)\.json|assets\.(win|osx-arm64|osx-x64)\.json|RELEASES(-osx-(arm64|x64))?)$")
    return archives + sorted(os.path.join(OUT, f) for f in os.listdir(OUT) if ours.match(f))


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
    installers = "--no-installers" not in sys.argv[1:]
    v = version()
    if not v:
        sys.exit("could not read the version from git")
    dirty = subprocess.run(["git", "status", "--porcelain"], cwd=ROOT, capture_output=True, text=True).stdout.strip()
    if dirty:
        print("warning: uncommitted changes; the commit shown in the app won't match this build", file=sys.stderr)
    if "-" in v:
        print(f"warning: this commit has no release tag; building pre-release {v}", file=sys.stderr)
    os.makedirs(OUT, exist_ok=True)
    # Notes shown by the app before it updates, and the text of the GitHub release.
    notes = os.path.join(OUT, f"release-notes-{v}.md")
    body = os.path.join(OUT, f"release-body-{v}.md")
    with open(notes, "w", encoding="utf-8") as f:
        f.write(release_notes(v))
    with open(body, "w", encoding="utf-8") as f:
        f.write(release_notes(v) + "\n" + (DOWNLOADS if installers else ""))
    archives = []
    for label, (runtime, framework, args) in FLAVOURS.items():
        with tempfile.TemporaryDirectory() as stage:
            for project in ("ScreenRecorder.App", "ScreenRecorder.Overlay"):
                subprocess.run(["dotnet", "publish", os.path.join(ROOT, "src", project), "-c", "Release", "-r", runtime,
                                *(["-f", framework] if project == "ScreenRecorder.App" else []),
                                "-p:PublishSingleFile=true", "-p:DebugType=none", f"-p:UpdateRepository={REPO}", "-v", "quiet", "--nologo", *args, "-o", stage], check=True)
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
            archives.append(path)
            print(f"{path}  ({os.path.getsize(path) / 1048576:.1f} MB)")
            if installers and label == "win-x64-standalone":
                build_windows_installer(stage, v, notes)
            if installers and label == "linux-x64":
                build_linux_packages(stage, v)
    if installers and sys.platform == "darwin":
        build_mac_installers(v, notes)
    elif installers:
        print("note: the macOS installer is only built on a Mac", file=sys.stderr)
    files = release_files(v, archives) if installers else archives
    rel = [os.path.relpath(f, ROOT).replace(os.sep, "/") for f in files]
    print("\nPublish with:\n  gh release create v%s --verify-tag --title \"ScreenRecorder %s\" --notes-file %s \\\n    %s"
          % (v, v, os.path.relpath(body, ROOT).replace(os.sep, "/"), " \\\n    ".join(f'"{f}"' for f in rel)))


if __name__ == "__main__":
    main()
