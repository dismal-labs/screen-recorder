# Installs the ScreenRecorder Cursor Overlay plugin and scripts into DaVinci Resolve (current user).
# Then restart Resolve.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$fusion = Join-Path $env:APPDATA 'Blackmagic Design\DaVinci Resolve\Support\Fusion'

$targets = @(
  @{ From = 'ScreenRecorderCursor.fuse';          To = 'Fuses' },
  @{ From = 'Cursor Overlay.setting';             To = 'Templates\Edit\Generators' },
  @{ From = 'ScreenRecorder Sync Cursor.py';      To = 'Scripts\Edit' },
  @{ From = 'ScreenRecorder Add Transcript.py';   To = 'Scripts\Edit' },
  @{ From = 'ScreenRecorder Circle Cameras.lua';  To = 'Scripts\Edit' }
)
foreach ($t in $targets) {
  $dir = Join-Path $fusion $t.To
  New-Item -ItemType Directory -Force -Path $dir | Out-Null
  Copy-Item -Force (Join-Path $here $t.From) $dir
  Write-Host "Installed $($t.From) -> $dir"
}

# Fuses are also read from ProgramData; copy there too when allowed (some Resolve builds only scan it).
$shared = Join-Path $env:ProgramData 'Blackmagic Design\DaVinci Resolve\Support\Fusion\Fuses'
try {
  New-Item -ItemType Directory -Force -Path $shared -ErrorAction Stop | Out-Null
  Copy-Item -Force (Join-Path $here 'ScreenRecorderCursor.fuse') $shared -ErrorAction Stop
  Write-Host "Installed ScreenRecorderCursor.fuse -> $shared"
} catch {
  Write-Host "(Skipped $shared - run as administrator if the Fuse doesn't appear.)"
}
Write-Host "`nRestart DaVinci Resolve. Then: Effects > Generators > 'Cursor Overlay', and Workspace > Scripts > Edit > 'ScreenRecorder Sync Cursor', 'ScreenRecorder Add Transcript' or 'ScreenRecorder Circle Cameras'."
