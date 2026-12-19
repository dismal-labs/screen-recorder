# macOS and Linux: use publish.sh.
# Builds a self-contained single-file ScreenRecorder.exe into .\artifacts\win-x64
# Optional: -FrameworkDependent for a small exe that needs the .NET 10 Runtime installed.
param([switch]$FrameworkDependent)
$ErrorActionPreference = 'Stop'
dotnet test ScreenRecorder.slnx
if ($FrameworkDependent) {
  dotnet publish src/ScreenRecorder.App -c Release -f net10.0-windows10.0.22621.0 -r win-x64 --self-contained false -p:PublishSingleFile=true -o artifacts/win-x64
} else {
  dotnet publish src/ScreenRecorder.App -c Release -f net10.0-windows10.0.22621.0 -r win-x64 --self-contained true -p:PublishSingleFile=true -o artifacts/win-x64
}
Write-Host "Built artifacts/win-x64/ScreenRecorder.exe  (ffmpeg is optional: only needed for the ffmpeg presets)"
