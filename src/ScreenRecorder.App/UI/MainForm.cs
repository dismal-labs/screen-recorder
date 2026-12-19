using ScreenRecorder.Core.Tools;
using System.Diagnostics;
using System.Globalization;
using NAudio.CoreAudioApi;
using ScreenRecorder.App.Audio;
using ScreenRecorder.App.Capture;
using ScreenRecorder.App.MediaFoundation;
using ScreenRecorder.App.Native;
using ScreenRecorder.App.Preview;
using ScreenRecorder.App.Recording;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Overlay;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.App.UI;

public sealed class MainForm : Form
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenRecorder", "settings.json");
    private static readonly string[] FrameRates = ["10", "15", "24", "25", "30", "48", "50", "60", "90", "120", "144", "23.976", "29.97", "59.94"];
    private const int HotkeyId = 0x5252;

    private RecordingSettings _settings = RecordingSettings.LoadOrDefault(SettingsPath);
    private RecordingSession? _session;
    private CancellationTokenSource? _startCts;
    private string? _ffmpeg;
    private bool _loading;
    private LayoutPreviewForm? _preview;

    private List<MonitorTarget> _monitors = [];
    private List<WindowTarget> _windows = [];
    // Keyed by CameraSettings.Key (the Media Foundation symbolic link).
    private readonly Dictionary<string, CameraSettings> _cameraSettings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CameraMode>> _cameraModes = new(StringComparer.Ordinal);

    // Screen
    private readonly CheckBox _chkScreen = new() { Text = "Record screen", AutoSize = true, Checked = true };
    private readonly RadioButton _rbMonitor = new() { Text = "Full screen", AutoSize = true, Checked = true };
    private readonly RadioButton _rbWindow = new() { Text = "Window", AutoSize = true };
    private readonly RadioButton _rbRegion = new() { Text = "Region", AutoSize = true };
    private readonly ComboBox _cboMonitor = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330 };
    private readonly ComboBox _cboWindow = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330, DropDownWidth = 600 };
    private readonly Button _btnRefreshWindows = new() { Text = "↻", Width = 32 };
    private readonly Button _btnSelectRegion = new() { Text = "Select…", AutoSize = true };
    private readonly NumericUpDown _numX = Num(-32768, 32767), _numY = Num(-32768, 32767), _numW = Num(16, 16384), _numH = Num(16, 16384);
    private readonly ComboBox _cboFps = new() { Width = 80 };
    private readonly ComboBox _cboEncoder = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330 };
    private readonly ComboBox _cboCursor = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330 };
    private readonly CheckBox _chkHideBorder = new() { Text = "Hide yellow capture border (Win11)", AutoSize = true };
    private readonly TextBox _txtExtraArgs = new() { Width = 330, PlaceholderText = "extra ffmpeg output args (ffmpeg presets only)" };

    // Cameras
    private readonly CheckedListBox _clbCameras = new() { Width = 420, Height = 80, CheckOnClick = true, IntegralHeight = false };
    private readonly Button _btnRefreshCameras = new() { Text = "↻ Refresh cameras", AutoSize = true };
    private readonly Label _lblCamera = new() { AutoSize = true, ForeColor = SystemColors.GrayText };
    private readonly ComboBox _cboCamMode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330, DropDownWidth = 420 };
    private readonly NumericUpDown _numCamW = Num(16, 8192), _numCamH = Num(16, 8192);
    private readonly ComboBox _cboCamFps = new() { Width = 80 };
    private readonly ComboBox _cboCamEncoder = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330 };

    // Audio
    private readonly CheckedListBox _clbOutputs = new() { Width = 420, Height = 80, CheckOnClick = true, IntegralHeight = false };
    private readonly CheckedListBox _clbInputs = new() { Width = 420, Height = 80, CheckOnClick = true, IntegralHeight = false };
    private readonly Button _btnRefreshAudio = new() { Text = "↻ Refresh audio devices", AutoSize = true };
    private readonly ComboBox _cboSampleFormat = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
    private readonly CheckBox _chkKeepAlive = new() { Text = "Keep loopback clocked (play silence)", AutoSize = true };
    private readonly NumericUpDown _numLatency = new() { Minimum = -500, Maximum = 500, DecimalPlaces = 1, Width = 70 };

    // Mouse
    private readonly CheckBox _chkMouse = new() { Text = "Record mouse track (mouse.csv)", AutoSize = true };
    private readonly NumericUpDown _numMouseHz = new() { Minimum = 0, Maximum = 1000, Width = 70 };
    private readonly CheckBox _chkRawMoves = new() { Text = "Also log every raw move", AutoSize = true };
    private readonly CheckBox _chkOverlay = new() { Text = "Render transparent cursor video after recording (cursor-overlay.mov)", AutoSize = true };
    private readonly NumericUpDown _numOverlayScale = new() { Minimum = 0, Maximum = 8, DecimalPlaces = 2, Increment = 0.25m, Width = 70 };
    private readonly CheckBox _chkOverlayClicks = new() { Text = "Click ripples", AutoSize = true };
    private readonly ComboBox _cboOverlayCodec = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly Button _btnRenderOverlay = new() { Text = "Render cursor overlay for a session…", AutoSize = true };

    // Timecode
    private readonly ComboBox _cboTcMode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
    private readonly TextBox _txtTcCustom = new() { Width = 100 };
    private readonly CheckBox _chkDropFrame = new() { Text = "Drop-frame (29.97/59.94)", AutoSize = true };
    private readonly CheckBox _chkAlignSecond = new() { Text = "Start on a whole second (frame-exact sync across rates)", AutoSize = true };

    // Output
    private readonly TextBox _txtFolder = new() { Width = 300 };
    private readonly TextBox _txtProject = new() { Width = 200, PlaceholderText = "optional" };
    private readonly TextBox _txtFfmpeg = new() { Width = 300, PlaceholderText = "optional – auto-detect (app folder or PATH)" };
    private readonly Label _lblFfmpeg = new() { AutoSize = true, MaximumSize = new Size(440, 0) };
    private readonly Button _btnGetFfmpeg = new() { Text = "Download ffmpeg (optional: ProRes / FFV1 / x264 presets, ≈120 MB)", AutoSize = true, Visible = false };
    private readonly CheckBox _chkOtio = new() { Text = "Write OpenTimelineIO timeline (timeline.otio)", AutoSize = true };
    private readonly CheckBox _chkExclude = new() { Text = "Hide this window from recordings", AutoSize = true };

    // Bottom
    private readonly Button _btnStart = new() { Text = "● Start recording  (Ctrl+Alt+R)", Height = 44, Dock = DockStyle.Fill, Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 11, FontStyle.Bold) };
    private readonly Button _btnPreview = new() { Text = "Preview layouts…", Dock = DockStyle.Fill };
    private readonly Label _lblStatus = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(FontFamily.GenericMonospace, 9.5f) };
    private readonly TextBox _txtLog = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font(FontFamily.GenericMonospace, 8.5f), WordWrap = false };
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 200 };
    private TableLayoutPanel _configPanel = null!;

    public MainForm()
    {
        Text = "ScreenRecorder";
        AutoScaleMode = AutoScaleMode.Dpi;
        Size = new Size(1000, 940);
        MinimumSize = new Size(900, 700);
        StartPosition = FormStartPosition.CenterScreen;
        BuildLayout();
        WireEvents();
        _statusTimer.Tick += (_, _) => { if (_session is not null) _lblStatus.Text = _session.StatusLine(); };
    }

    private static NumericUpDown Num(int min, int max) => new() { Minimum = min, Maximum = max, Width = 70 };

    private static Label L(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0), FlowDirection = FlowDirection.LeftToRight };
        p.Controls.AddRange(controls);
        return p;
    }

    /// <summary>
    /// Lays out option buttons with their controls in one shared container, so WinForms treats them as a single
    /// radio group (only one can be selected).
    /// </summary>
    private static TableLayoutPanel SourceGroup(params (RadioButton? Option, Control Controls)[] rows)
    {
        var t = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Margin = new Padding(0), Padding = new Padding(0) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foreach (var (option, controls) in rows)
        {
            if (option is not null) t.Controls.Add(option);
            else t.Controls.Add(new Label { AutoSize = true });
            t.Controls.Add(controls);
        }
        return t;
    }

    private static GroupBox Group(string title, params Control[] rows)
    {
        var stack = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
        stack.Controls.AddRange(rows);
        var g = new GroupBox { Text = title, AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(8) };
        g.Controls.Add(stack);
        return g;
    }

    private void BuildLayout()
    {
        _cboFps.Items.AddRange(FrameRates);
        _cboCamFps.Items.AddRange(FrameRates);
        FillEncoderLists();
        _cboSampleFormat.Items.AddRange(["32-bit float", "24-bit PCM", "16-bit PCM"]);
        _cboTcMode.Items.AddRange(["Time of day", "Zero (00:00:00:00)", "Custom start"]);
        _cboCursor.Items.AddRange(["Not in video – separate track only (best for editing)", "In the video (burned in) – plus separate track"]);
        FillOverlayCodecs();

        var screen = Group("Screen video",
            _chkScreen,
            SourceGroup(
                (_rbMonitor, Row(_cboMonitor)),
                (_rbWindow, Row(_cboWindow, _btnRefreshWindows)),
                (_rbRegion, Row(_btnSelectRegion, L("X"), _numX, L("Y"), _numY)),
                (null, Row(L("W"), _numW, L("H"), _numH))),
            Row(L("Frame rate"), _cboFps, L("fps")),
            Row(L("Encoder"), _cboEncoder),
            Row(L("Cursor"), _cboCursor),
            Row(_chkHideBorder),
            Row(L("Args"), _txtExtraArgs));

        var cameras = Group("Cameras (webcams / capture cards) – each is a separate video track",
            Row(_btnRefreshCameras),
            _clbCameras,
            _lblCamera,
            Row(L("Mode"), _cboCamMode),
            Row(L("Size"), _numCamW, L("x"), _numCamH, L("  fps"), _cboCamFps),
            Row(L("Encoder"), _cboCamEncoder));

        var audio = Group("Audio – each device is a separate Broadcast WAV track",
            L("System audio (what you hear) – output devices:"),
            _clbOutputs,
            L("Microphones / line inputs:"),
            _clbInputs,
            Row(_btnRefreshAudio),
            Row(L("Format"), _cboSampleFormat, L("  Latency comp. (ms)"), _numLatency),
            _chkKeepAlive);

        var mouse = Group("Mouse track (always recorded separately as mouse.csv)",
            _chkMouse,
            Row(L("Position samples per second"), _numMouseHz),
            _chkRawMoves,
            _chkOverlay,
            Row(L("Cursor size (0 = match display scaling)"), _numOverlayScale, _chkOverlayClicks),
            Row(L("Overlay codec"), _cboOverlayCodec));

        var timecode = Group("Timecode / sync",
            Row(L("Start"), _cboTcMode, _txtTcCustom),
            _chkDropFrame,
            _chkAlignSecond);

        var btnBrowse = new Button { Text = "…", Width = 32 };
        btnBrowse.Click += (_, _) =>
        {
            using var d = new FolderBrowserDialog { SelectedPath = _txtFolder.Text, ShowNewFolderButton = true };
            if (d.ShowDialog(this) == DialogResult.OK) _txtFolder.Text = d.SelectedPath;
        };
        var btnOpen = new Button { Text = "Open", AutoSize = true };
        btnOpen.Click += (_, _) => OpenFolder(_txtFolder.Text);
        var btnFfmpeg = new Button { Text = "…", Width = 32 };
        btnFfmpeg.Click += (_, _) =>
        {
            using var d = new OpenFileDialog { Filter = "ffmpeg.exe|ffmpeg.exe|Executables|*.exe" };
            if (d.ShowDialog(this) == DialogResult.OK) { _txtFfmpeg.Text = d.FileName; _ = DetectFfmpegAsync(); }
        };
        _btnGetFfmpeg.Click += async (_, _) => await DownloadFfmpegAsync();
        var output = Group("Output",
            Row(L("Folder"), _txtFolder, btnBrowse, btnOpen),
            Row(L("Project"), _txtProject),
            Row(L("ffmpeg"), _txtFfmpeg, btnFfmpeg),
            _lblFfmpeg,
            _btnGetFfmpeg,
            _chkOtio,
            _chkExclude,
            _btnRenderOverlay);

        var left = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill };
        left.Controls.AddRange([screen, cameras]);
        var right = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill };
        right.Controls.AddRange([audio, mouse, timecode, output]);

        _configPanel = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, AutoScroll = true };
        _configPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _configPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _configPanel.Controls.Add(left, 0, 0);
        _configPanel.Controls.Add(right, 1, 0);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 4, ColumnCount = 1, Padding = new Padding(6) };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 72));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 28));
        root.Controls.Add(_configPanel, 0, 0);
        var actions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 78));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 22));
        actions.Controls.Add(_btnStart, 0, 0);
        actions.Controls.Add(_btnPreview, 1, 0);
        root.Controls.Add(actions, 0, 1);
        root.Controls.Add(_lblStatus, 0, 2);
        root.Controls.Add(_txtLog, 0, 3);
        Controls.Add(root);
    }

    private void WireEvents()
    {
        _btnRefreshWindows.Click += (_, _) => RefreshWindows();
        _btnSelectRegion.Click += (_, _) => SelectRegion();
        _btnRefreshAudio.Click += (_, _) => RefreshAudio();
        _btnRefreshCameras.Click += async (_, _) => await RefreshCamerasAsync();
        _btnStart.Click += async (_, _) => await StartStopAsync();
        _btnPreview.Click += async (_, _) => await ShowPreviewAsync();
        _btnRenderOverlay.Click += async (_, _) =>
        {
            using var d = new FolderBrowserDialog { SelectedPath = _txtFolder.Text, Description = "Choose a recorded session folder (contains session.json)" };
            if (d.ShowDialog(this) == DialogResult.OK) { CollectSettings(); await RenderOverlayAsync(d.SelectedPath); }
        };
        _cboWindow.DropDown += (_, _) => { if (_cboWindow.Items.Count == 0) RefreshWindows(); };
        _cboWindow.SelectedIndexChanged += (_, _) => { if (!_loading) _rbWindow.Checked = true; };
        _cboMonitor.SelectedIndexChanged += (_, _) => { if (!_loading) _rbMonitor.Checked = true; };
        foreach (var n in new[] { _numX, _numY, _numW, _numH }) n.ValueChanged += (_, _) => { if (!_loading) _rbRegion.Checked = true; };
        _cboTcMode.SelectedIndexChanged += (_, _) => _txtTcCustom.Enabled = _cboTcMode.SelectedIndex == 2;
        _cboEncoder.SelectedIndexChanged += (_, _) => UpdateArgsEnabled();
        _chkExclude.CheckedChanged += (_, _) => ApplyCaptureExclusion();
        _txtFfmpeg.Leave += async (_, _) => await DetectFfmpegAsync();

        _clbCameras.ItemCheck += (_, e) => BeginInvoke(() => OnCameraChecked(e.Index));
        _clbCameras.SelectedIndexChanged += async (_, _) => await LoadCameraEditorAsync();
        _cboCamMode.SelectedIndexChanged += (_, _) => OnCameraModeChanged();
        _numCamW.ValueChanged += (_, _) => SaveCameraEditor();
        _numCamH.ValueChanged += (_, _) => SaveCameraEditor();
        _cboCamFps.TextChanged += (_, _) => SaveCameraEditor();
        _cboCamEncoder.SelectedIndexChanged += (_, _) => SaveCameraEditor();
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _loading = true;
        try
        {
            ApplySettingsToUi();
            RefreshMonitors();
            RefreshWindows();
            RefreshAudio();
        }
        finally { _loading = false; }
        ApplyCaptureExclusion();
        Log($"ScreenRecorder started (log file: {LogFile}).");
        Log("Ready. Ctrl+Alt+R starts/stops recording from anywhere.");
        await DetectFfmpegAsync();
        if (_ffmpeg is null) MoveOffFfmpegPresets();
        await RefreshCamerasAsync();
    }

    /// <summary>
    /// ffmpeg is optional now. If settings from an older version select ffmpeg presets and ffmpeg isn't
    /// installed, switch them to the built-in default instead of failing at Start.
    /// </summary>
    private void MoveOffFfmpegPresets()
    {
        var fallback = EncoderPreset.Default;
        if (EncoderPreset.All[Math.Max(0, _cboEncoder.SelectedIndex)].RequiresFfmpeg)
        {
            Log($"ffmpeg isn't installed, so the screen encoder was switched to '{fallback.DisplayName}'.");
            _cboEncoder.SelectedIndex = IndexOfPreset(fallback.Id);
        }
        foreach (var cam in _cameraSettings.Values.Concat(_settings.Cameras))
        {
            if (!EncoderPreset.ById(cam.EncoderPreset).RequiresFfmpeg) continue;
            Log($"ffmpeg isn't installed, so camera '{cam.DeviceName}' now uses '{fallback.DisplayName}'.");
            cam.EncoderPreset = fallback.Id;
        }
        if ((OverlayCodec)Math.Max(0, _cboOverlayCodec.SelectedIndex) != OverlayCodec.PngBuiltin)
        {
            Log("ffmpeg isn't installed, so the cursor overlay will be written as PNG-in-MOV (built in).");
            _cboOverlayCodec.SelectedIndex = (int)OverlayCodec.PngBuiltin;
        }
    }

    private void FillEncoderLists()
    {
        bool has = _ffmpeg is not null;
        foreach (var box in new[] { _cboEncoder, _cboCamEncoder })
        {
            int sel = box.SelectedIndex;
            box.BeginUpdate();
            box.Items.Clear();
            foreach (var p in EncoderPreset.All) box.Items.Add(p.DisplayNameFor(has));
            box.SelectedIndex = sel >= 0 && sel < box.Items.Count ? sel : -1;
            box.EndUpdate();
        }
    }

    private void FillOverlayCodecs()
    {
        bool has = _ffmpeg is not null;
        string Mark(string s) => has ? s : s + "  [needs ffmpeg]";
        int sel = _cboOverlayCodec.SelectedIndex;
        _cboOverlayCodec.Items.Clear();
        // Index = (int)OverlayCodec
        _cboOverlayCodec.Items.AddRange([Mark("ProRes 4444 + alpha (ffmpeg)"), Mark("QuickTime Animation (ffmpeg)"), Mark("PNG in MOV (ffmpeg)"), "PNG in MOV + alpha – built in"]);
        _cboOverlayCodec.SelectedIndex = sel >= 0 && sel < _cboOverlayCodec.Items.Count ? sel : (int)OverlayCodec.PngBuiltin;
    }

    private void UpdateArgsEnabled() =>
        _txtExtraArgs.Enabled = EncoderPreset.All[Math.Max(0, _cboEncoder.SelectedIndex)].RequiresFfmpeg;

    private async Task DownloadFfmpegAsync()
    {
        _btnGetFfmpeg.Enabled = false;
        try
        {
            using var dlg = new FfmpegDownloadForm(Log);
            var ok = dlg.ShowDialog(this) == DialogResult.OK;
            if (ok) Log($"ffmpeg installed: {dlg.InstalledPath}");
            await DetectFfmpegAsync();
        }
        catch (Exception ex)
        {
            Log("ffmpeg download error: " + ex);
            MessageBox.Show(this, ex.Message + "\n\nLog file: " + LogFile, "ffmpeg download", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { _btnGetFfmpeg.Enabled = true; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (!NativeMethods.RegisterHotKey(Handle, HotkeyId, NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT, (uint)Keys.R))
            Log("Ctrl+Alt+R hotkey is in use by another application.");
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_HOTKEY && m.WParam == HotkeyId && _btnStart.Enabled)
            _btnStart.PerformClick();
        base.WndProc(ref m);
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        if (_session is not null)
        {
            if (MessageBox.Show(this, "A recording is in progress. Stop and save it before closing?", "ScreenRecorder",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            {
                e.Cancel = true;
                return;
            }
            e.Cancel = true;
            await StopAsync();
            Close();
            return;
        }
        _preview?.Close(); // remembers the layout and stops the cameras
        _preview?.Released.Wait(3000);
        try { CollectSettings(); _settings.Save(SettingsPath); } catch (Exception) { }
        NativeMethods.UnregisterHotKey(Handle, HotkeyId);
        base.OnFormClosing(e);
    }

    // ───────────────────────── device lists ─────────────────────────

    private void RefreshMonitors()
    {
        _monitors = CaptureTargets.Monitors();
        _cboMonitor.Items.Clear();
        foreach (var m in _monitors) _cboMonitor.Items.Add(m);
        var idx = _monitors.FindIndex(m => m.DeviceName == _settings.Screen.MonitorDevice);
        if (_cboMonitor.Items.Count > 0) _cboMonitor.SelectedIndex = Math.Max(0, idx);
    }

    private void RefreshWindows()
    {
        var selected = (_cboWindow.SelectedItem as WindowTarget)?.Handle;
        var wasLoading = _loading;
        _loading = true;
        _windows = CaptureTargets.Windows(Handle);
        _cboWindow.Items.Clear();
        foreach (var w in _windows) _cboWindow.Items.Add(w);
        var idx = _windows.FindIndex(w => w.Handle == selected);
        if (idx < 0) idx = _windows.FindIndex(w => w.IsBrowser);
        if (_cboWindow.Items.Count > 0) _cboWindow.SelectedIndex = Math.Max(0, idx);
        _loading = wasLoading;
    }

    private void RefreshAudio()
    {
        var chosen = _settings.Audio.Devices.Select(d => d.DeviceId).ToHashSet();
        foreach (var item in _clbOutputs.CheckedItems.Cast<AudioEndpoint>().Concat(_clbInputs.CheckedItems.Cast<AudioEndpoint>()))
            chosen.Add(item.Id);
        try
        {
            Fill(_clbOutputs, AudioDevices.List(DataFlow.Render), chosen);
            Fill(_clbInputs, AudioDevices.List(DataFlow.Capture), chosen);
        }
        catch (Exception ex) { Log("Audio device enumeration failed: " + ex.Message); }

        static void Fill(CheckedListBox box, List<AudioEndpoint> devices, HashSet<string> chosen)
        {
            box.Items.Clear();
            foreach (var d in devices) box.Items.Add(d, chosen.Contains(d.Id));
        }
    }

    private async Task RefreshCamerasAsync()
    {
        _btnRefreshCameras.Enabled = false;
        _lblCamera.Text = "Looking for cameras…";
        try
        {
            var devices = await Task.Run(MfCameras.List); // Media Foundation, on an MTA thread-pool thread
            var checkedKeys = _clbCameras.CheckedItems.Cast<CameraDevice>().Select(d => d.SymbolicLink).ToHashSet();
            foreach (var c in _settings.Cameras)
            {
                // Older settings only stored the name: attach the device's symbolic link.
                if (string.IsNullOrEmpty(c.SymbolicLink) && devices.FirstOrDefault(d => d.Name == c.DeviceName) is { } match)
                    c.SymbolicLink = match.SymbolicLink;
                _cameraSettings.TryAdd(c.Key, c);
                checkedKeys.Add(c.Key);
            }
            _clbCameras.Items.Clear();
            foreach (var d in devices) _clbCameras.Items.Add(d, checkedKeys.Contains(d.SymbolicLink));
            _lblCamera.Text = devices.Count == 0 ? "No cameras found." : "Select a camera to edit its settings.";
            if (_clbCameras.Items.Count > 0) _clbCameras.SelectedIndex = 0;
        }
        catch (Exception ex) { _lblCamera.Text = "Camera listing failed: " + ex.Message; Log("Camera listing failed: " + ex); }
        finally { _btnRefreshCameras.Enabled = true; }
    }

    private void OnCameraChecked(int index)
    {
        if (index < 0 || index >= _clbCameras.Items.Count) return;
        var dev = (CameraDevice)_clbCameras.Items[index];
        if (_clbCameras.GetItemChecked(index))
            _cameraSettings.TryAdd(dev.SymbolicLink, NewCamera(dev));
    }

    private static CameraSettings NewCamera(CameraDevice d) => new() { DeviceName = d.Name, SymbolicLink = d.SymbolicLink };

    private CameraDevice? SelectedCamera => _clbCameras.SelectedItem as CameraDevice;

    private async Task LoadCameraEditorAsync()
    {
        if (SelectedCamera is not { } dev) return;
        var key = dev.SymbolicLink;
        var cam = _cameraSettings.TryGetValue(key, out var c) ? c : NewCamera(dev);
        _cameraSettings.TryAdd(key, cam);
        _loading = true;
        try
        {
            _numCamW.Value = Math.Clamp(cam.Width, 16, 8192);
            _numCamH.Value = Math.Clamp(cam.Height, 16, 8192);
            _cboCamFps.Text = cam.FrameRate;
            _cboCamEncoder.SelectedIndex = IndexOfPreset(cam.EncoderPreset);
            _cboCamMode.Items.Clear();
            _cboCamMode.Items.Add("Auto (best mode for size/fps, scaled to fit)");
            _cboCamMode.SelectedIndex = 0;
        }
        finally { _loading = false; }

        if (!_cameraModes.TryGetValue(key, out var modes))
        {
            _lblCamera.Text = $"Reading modes of '{dev.Name}'…";
            try { modes = await Task.Run(() => MfCameras.ListModes(key)); }
            catch (Exception ex) { modes = []; Log($"Could not read modes of '{dev.Name}': {ex.Message}"); }
            _cameraModes[key] = modes;
            _lblCamera.Text = $"{dev.Name}: {modes.Count} modes";
        }
        if (SelectedCamera?.SymbolicLink != key) return;
        _loading = true;
        try
        {
            foreach (var m in modes) _cboCamMode.Items.Add(m);
            var idx = modes.FindIndex(m => m.Key == cam.ModeKey);
            _cboCamMode.SelectedIndex = idx + 1;
        }
        finally { _loading = false; }
    }

    private void OnCameraModeChanged()
    {
        if (_loading) return;
        if (_cboCamMode.SelectedItem is CameraMode m)
        {
            _loading = true;
            _numCamW.Value = Math.Clamp(m.Width & ~1, 16, 8192);
            _numCamH.Value = Math.Clamp(m.Height & ~1, 16, 8192);
            _cboCamFps.Text = m.FpsText;
            _loading = false;
        }
        SaveCameraEditor();
    }

    private void SaveCameraEditor()
    {
        if (_loading || SelectedCamera is not { } dev || !_cameraSettings.TryGetValue(dev.SymbolicLink, out var cam)) return;
        cam.Width = (int)_numCamW.Value & ~1;
        cam.Height = (int)_numCamH.Value & ~1;
        cam.FrameRate = _cboCamFps.Text.Trim();
        cam.EncoderPreset = EncoderPreset.All[Math.Max(0, _cboCamEncoder.SelectedIndex)].Id;
        cam.ModeKey = (_cboCamMode.SelectedItem as CameraMode)?.Key;
        cam.InputFormat = null;
    }

    private void SelectRegion()
    {
        var wasVisible = Visible;
        Hide();
        try
        {
            Thread.Sleep(200);
            using var f = new RegionSelectorForm();
            if (f.ShowDialog() == DialogResult.OK && f.Selection is { } r)
            {
                _loading = true;
                _numX.Value = r.X; _numY.Value = r.Y;
                _numW.Value = Math.Clamp(r.Width & ~1, 16, 16384);
                _numH.Value = Math.Clamp(r.Height & ~1, 16, 16384);
                _loading = false;
                _rbRegion.Checked = true;
            }
        }
        finally { if (wasVisible) Show(); Activate(); }
    }

    private async Task DetectFfmpegAsync()
    {
        _ffmpeg = FfmpegTools.Locate(_txtFfmpeg.Text.Trim());
        string? failure = null;
        if (_ffmpeg is not null)
        {
            try
            {
                var v = await FfmpegTools.VersionAsync(_ffmpeg);
                _btnGetFfmpeg.Visible = false;
                _lblFfmpeg.ForeColor = Color.DarkGreen;
                _lblFfmpeg.Text = $"ffmpeg {v}  ({_ffmpeg}) – ffmpeg presets available.";
            }
            catch (Exception ex)
            {
                failure = ex.Message;
                _ffmpeg = null;
            }
        }
        if (_ffmpeg is null)
        {
            _lblFfmpeg.ForeColor = failure is null ? SystemColors.GrayText : Color.Firebrick;
            _lblFfmpeg.Text = failure is null
                ? "ffmpeg not installed (optional). Recording, cameras and the cursor overlay use the built-in " +
                  "Windows encoders. ffmpeg only adds the ProRes, FFV1 and x264/NVENC presets."
                : $"ffmpeg failed to run: {failure}. The built-in encoders still work.";
            _btnGetFfmpeg.Visible = true;
        }
        var wasLoading = _loading;
        _loading = true;
        try
        {
            FillEncoderLists();
            FillOverlayCodecs();
        }
        finally { _loading = wasLoading; }
    }

    private void ApplyCaptureExclusion()
    {
        if (!IsHandleCreated) return;
        NativeMethods.SetWindowDisplayAffinity(Handle, _chkExclude.Checked ? NativeMethods.WDA_EXCLUDEFROMCAPTURE : NativeMethods.WDA_NONE);
    }

    // ───────────────────────── settings <-> UI ─────────────────────────

    private static int IndexOfPreset(string id) => Math.Max(0, EncoderPreset.All.ToList().FindIndex(p => p.Id == id));

    private void ApplySettingsToUi()
    {
        var s = _settings;
        _chkScreen.Checked = s.Screen.Enabled;
        _rbMonitor.Checked = s.Screen.Source == CaptureSourceKind.Monitor;
        _rbWindow.Checked = s.Screen.Source == CaptureSourceKind.Window;
        _rbRegion.Checked = s.Screen.Source == CaptureSourceKind.Region;
        _numX.Value = Math.Clamp(s.Screen.RegionX, -32768, 32767);
        _numY.Value = Math.Clamp(s.Screen.RegionY, -32768, 32767);
        _numW.Value = Math.Clamp(s.Screen.RegionWidth, 16, 16384);
        _numH.Value = Math.Clamp(s.Screen.RegionHeight, 16, 16384);
        _cboFps.Text = s.Screen.FrameRate;
        _cboEncoder.SelectedIndex = IndexOfPreset(s.Screen.EncoderPreset);
        _cboCursor.SelectedIndex = s.Screen.CaptureCursor ? 1 : 0;
        _chkHideBorder.Checked = s.Screen.HideCaptureBorder;
        _txtExtraArgs.Text = s.Screen.ExtraFfmpegArgs ?? "";

        _cboSampleFormat.SelectedIndex = (int)s.Audio.SampleFormat;
        _chkKeepAlive.Checked = s.Audio.KeepAliveLoopback;
        _numLatency.Value = (decimal)Math.Clamp(s.Audio.LatencyCompensationMs, -500, 500);

        _chkMouse.Checked = s.Mouse.Enabled;
        _numMouseHz.Value = Math.Clamp(s.Mouse.SampleRateHz, 0, 1000);
        _chkRawMoves.Checked = s.Mouse.RecordRawMoves;
        _chkOverlay.Checked = s.Mouse.RenderOverlay;
        _numOverlayScale.Value = (decimal)Math.Clamp(s.Mouse.OverlayScale, 0, 8);
        _chkOverlayClicks.Checked = s.Mouse.OverlayClicks;
        _cboOverlayCodec.SelectedIndex = (int)s.Mouse.OverlayCodec;

        _cboTcMode.SelectedIndex = (int)s.Timecode.Mode;
        _txtTcCustom.Text = s.Timecode.CustomStart;
        _txtTcCustom.Enabled = s.Timecode.Mode == TimecodeMode.Custom;
        _chkDropFrame.Checked = s.Timecode.DropFrame;
        _chkAlignSecond.Checked = s.Timecode.AlignStartToWholeSecond;

        _txtFolder.Text = s.OutputFolder;
        _txtProject.Text = s.Project;
        _txtFfmpeg.Text = s.FfmpegPath;
        _chkOtio.Checked = s.WriteOtioTimeline;
        _chkExclude.Checked = s.ExcludeRecorderWindowFromCapture;
    }

    private void CollectSettings()
    {
        var s = _settings;
        s.Screen.Enabled = _chkScreen.Checked;
        s.Screen.Source = _rbWindow.Checked ? CaptureSourceKind.Window : _rbRegion.Checked ? CaptureSourceKind.Region : CaptureSourceKind.Monitor;
        s.Screen.MonitorDevice = (_cboMonitor.SelectedItem as MonitorTarget)?.DeviceName;
        s.Screen.RegionX = (int)_numX.Value;
        s.Screen.RegionY = (int)_numY.Value;
        s.Screen.RegionWidth = (int)_numW.Value;
        s.Screen.RegionHeight = (int)_numH.Value;
        s.Screen.FrameRate = _cboFps.Text.Trim();
        s.Screen.EncoderPreset = EncoderPreset.All[Math.Max(0, _cboEncoder.SelectedIndex)].Id;
        s.Screen.CaptureCursor = _cboCursor.SelectedIndex == 1;
        s.Screen.HideCaptureBorder = _chkHideBorder.Checked;
        s.Screen.ExtraFfmpegArgs = string.IsNullOrWhiteSpace(_txtExtraArgs.Text) ? null : _txtExtraArgs.Text.Trim();

        SaveCameraEditor();
        s.Cameras = _clbCameras.CheckedItems.Cast<CameraDevice>()
            .Select(d => _cameraSettings.TryGetValue(d.SymbolicLink, out var c) ? c : NewCamera(d))
            .ToList();

        s.Audio.Devices = _clbOutputs.CheckedItems.Cast<AudioEndpoint>().Select(d => new AudioDeviceSelection { DeviceId = d.Id, Name = d.Name, Loopback = true })
            .Concat(_clbInputs.CheckedItems.Cast<AudioEndpoint>().Select(d => new AudioDeviceSelection { DeviceId = d.Id, Name = d.Name, Loopback = false }))
            .ToList();
        s.Audio.SampleFormat = (OutputSampleFormat)Math.Max(0, _cboSampleFormat.SelectedIndex);
        s.Audio.KeepAliveLoopback = _chkKeepAlive.Checked;
        s.Audio.LatencyCompensationMs = (double)_numLatency.Value;

        s.Mouse.Enabled = _chkMouse.Checked;
        s.Mouse.SampleRateHz = (int)_numMouseHz.Value;
        s.Mouse.RecordRawMoves = _chkRawMoves.Checked;
        s.Mouse.RenderOverlay = _chkOverlay.Checked;
        s.Mouse.OverlayScale = (double)_numOverlayScale.Value;
        s.Mouse.OverlayClicks = _chkOverlayClicks.Checked;
        s.Mouse.OverlayCodec = (OverlayCodec)Math.Max(0, _cboOverlayCodec.SelectedIndex);

        s.Timecode.Mode = (TimecodeMode)Math.Max(0, _cboTcMode.SelectedIndex);
        s.Timecode.CustomStart = _txtTcCustom.Text.Trim();
        s.Timecode.DropFrame = _chkDropFrame.Checked;
        s.Timecode.AlignStartToWholeSecond = _chkAlignSecond.Checked;

        s.OutputFolder = _txtFolder.Text.Trim();
        s.Project = _txtProject.Text.Trim();
        s.FfmpegPath = _txtFfmpeg.Text.Trim();
        s.WriteOtioTimeline = _chkOtio.Checked;
        s.ExcludeRecorderWindowFromCapture = _chkExclude.Checked;
    }

    private ScreenTarget? BuildTarget()
    {
        if (!_chkScreen.Checked) return null;
        if (_rbWindow.Checked)
        {
            if (_cboWindow.SelectedItem is not WindowTarget w) throw new InvalidOperationException("Choose a window to record.");
            if (!NativeMethods.IsWindow(w.Handle)) throw new InvalidOperationException("That window no longer exists; refresh the list.");
            return new ScreenTarget(CaptureSourceKind.Window, null, w, null);
        }
        if (_rbRegion.Checked)
            return new ScreenTarget(CaptureSourceKind.Region, null, null,
                new RectI((int)_numX.Value, (int)_numY.Value, (int)_numW.Value, (int)_numH.Value));
        if (_cboMonitor.SelectedItem is not MonitorTarget m) throw new InvalidOperationException("Choose a monitor.");
        return new ScreenTarget(CaptureSourceKind.Monitor, m, null, null);
    }

    // ───────────────────────── layout preview ─────────────────────────

    /// <summary>Opens the live layout viewer with the current choices (again: reopens it with the new choices).</summary>
    private async Task ShowPreviewAsync()
    {
        _btnPreview.Enabled = _btnStart.Enabled = false; // Start would race for the same devices
        try
        {
            CollectSettings();
            ScreenTarget? target;
            try { target = BuildTarget(); }
            catch (InvalidOperationException ex)
            {
                MessageBox.Show(this, ex.Message, "Layout preview", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            await ClosePreviewAsync();
            if (IsDisposed) return;
            // The recorded cursor is usually a separate overlay; show the live one so the picture looks finished.
            var inputs = new WindowsPreviewInputs(target, _settings.Screen.CaptureCursor || _settings.Mouse.Enabled,
                _settings.Screen.HideCaptureBorder, _settings.Cameras, _settings.Audio.Devices.Where(d => !d.Loopback).ToList(), Log);
            var form = _preview = new LayoutPreviewForm(inputs, _settings.PreviewLayout, Log);
            form.FormClosed += (_, _) => _settings.PreviewLayout = form.LayoutId;
            form.Show(this);
        }
        finally { _btnPreview.Enabled = _btnStart.Enabled = true; }
    }

    /// <summary>Closes the viewer and waits until its cameras and microphones are free again.</summary>
    private async Task ClosePreviewAsync()
    {
        if (_preview is not { } form) return;
        form.Close();
        await form.Released; // also covers a viewer the user closed a moment ago
        _preview = null;
    }

    // ───────────────────────── recording ─────────────────────────

    private async Task StartStopAsync()
    {
        if (_session is null) await StartAsync();
        else await StopAsync();
    }

    private async Task StartAsync()
    {
        CollectSettings();
        var errors = _settings.Validate(ffmpegAvailable: _ffmpeg is not null);
        ScreenTarget? target = null;
        try { target = BuildTarget(); }
        catch (InvalidOperationException ex) { errors.Add(ex.Message); }
        if (errors.Count > 0)
        {
            MessageBox.Show(this, string.Join(Environment.NewLine, errors), "Cannot start recording", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try { _settings.Save(SettingsPath); } catch (Exception ex) { Log("Could not save settings: " + ex.Message); }

        _btnStart.Enabled = _btnPreview.Enabled = false;
        await ClosePreviewAsync();
        if (IsDisposed) return; // the app was closed meanwhile
        _session = new RecordingSession(_settings, target, _ffmpeg, Log);
        _startCts = new CancellationTokenSource();
        SetRecordingUi(true);
        Log($"Starting session in {_session.Folder}");
        _statusTimer.Start();
        try
        {
            await _session.StartAsync(_startCts.Token);
            Log("Recording.");
        }
        catch (Exception ex)
        {
            Log("Start failed: " + ex.Message);
            MessageBox.Show(this, ex.Message, "Recording failed to start", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _session.Dispose();
            _session = null;
            _statusTimer.Stop();
            SetRecordingUi(false);
        }
        finally { _btnStart.Enabled = true; }
    }

    private async Task StopAsync()
    {
        if (_session is null) return;
        var session = _session;
        _btnStart.Enabled = false;
        _btnStart.Text = "Finishing…";
        try
        {
            var progress = new Progress<string>(m => _lblStatus.Text = m);
            var manifest = await session.StopAsync(progress);
            _statusTimer.Stop();
            Log($"Saved {manifest.Tracks.Count} tracks, {manifest.DurationSeconds:0.00} s, start TC {manifest.Timecode.MasterStart} → {session.Folder}");
            foreach (var t in manifest.Tracks)
                Log($"   {t.Kind,-5} {t.File}  {(t.Frames is { } f ? $"{f} frames" : t.SampleFrames is { } sf ? $"{sf} samples" : t.Rows is { } r ? $"{r} rows" : "")}  TC {t.StartTimecode}{(t.Error is null ? "" : "  ERROR: " + t.Error)}");
            foreach (var w in manifest.Warnings) Log("   ⚠ " + w);
            _lblStatus.Text = $"Saved: {session.Folder}";
            if (_settings.Mouse.RenderOverlay && manifest.Tracks.Any(t => t.Kind == "mouse") && manifest.Tracks.Any(t => t.Role == "screen" && t.Error is null))
            {
                if (_settings.Screen.CaptureCursor)
                    Log("Cursor is burned into the video, so the cursor overlay wasn't rendered (it would show a second cursor). Use 'Render cursor overlay…' if you want it anyway.");
                else
                    await RenderOverlayAsync(session.Folder);
            }
        }
        catch (Exception ex)
        {
            _statusTimer.Stop();
            Log("Stop failed: " + ex);
            MessageBox.Show(this, ex.Message, "Error while stopping", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            session.Dispose();
            _session = null;
            SetRecordingUi(false);
            _btnStart.Enabled = true;
        }
    }

    private async Task RenderOverlayAsync(string folder)
    {
        _btnRenderOverlay.Enabled = false;
        try
        {
            var options = new CursorOverlayOptions { Scale = _settings.Mouse.OverlayScale, ShowClicks = _settings.Mouse.OverlayClicks };
            var progress = new Progress<double>(p => _lblStatus.Text = $"Rendering cursor overlay… {p:P0}");
            var codec = CursorOverlayExporter.EffectiveCodec(_settings.Mouse.OverlayCodec, _ffmpeg is not null);
            if (codec != _settings.Mouse.OverlayCodec) Log("ffmpeg isn't installed: writing the cursor overlay as PNG-in-MOV (built in).");
            var file = await Task.Run(() => CursorOverlayExporter.ExportSessionAsync(folder, _ffmpeg, options, codec, progress));
            Log($"Cursor overlay written: {file} (place it on the track above screen.mov)");
            _lblStatus.Text = $"Saved: {folder}";
        }
        catch (Exception ex) { Log("Cursor overlay failed: " + ex.Message); }
        finally { _btnRenderOverlay.Enabled = true; }
    }

    private void SetRecordingUi(bool recording)
    {
        _configPanel.Enabled = !recording;
        _btnPreview.Enabled = !recording;
        _btnStart.Text = recording ? "■ Stop recording  (Ctrl+Alt+R)" : "● Start recording  (Ctrl+Alt+R)";
        _btnStart.BackColor = recording ? Color.MistyRose : SystemColors.Control;
    }

    public static readonly string LogFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenRecorder", "logs", "ScreenRecorder.log");
    private static readonly object LogFileLock = new();

    private void Log(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {message}";
        lock (LogFileLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
                File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd} {line}{Environment.NewLine}");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => _txtLog.AppendText(line + Environment.NewLine)); return; }
        _txtLog.AppendText(line + Environment.NewLine);
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception) { }
    }
}
