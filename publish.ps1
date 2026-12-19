# Builds a self-contained single-file ScreenRecorder.exe into .\artifacts\win-x64
# Optional: -FrameworkDependent for a small exe that needs the .NET 10 Desktop Runtime installed.
param([switch]$FrameworkDependent)
$ErrorActionPreference = 'Stop'
dotnet test tests/ScreenRecorder.Core.Tests
if ($FrameworkDependent) {
  dotnet publish src/ScreenRecorder.App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o artifacts/win-x64
} else {
  dotnet publish src/ScreenRecorder.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o artifacts/win-x64
}
Write-Host "Built artifacts/win-x64/ScreenRecorder.exe  (ffmpeg is optional: only needed for the ffmpeg presets)"
