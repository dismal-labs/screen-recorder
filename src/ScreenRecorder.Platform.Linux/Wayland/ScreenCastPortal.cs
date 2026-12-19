using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace ScreenRecorder.Platform.Linux.Wayland;

internal enum PortalCursor : uint { Hidden = 1, Embedded = 2, Metadata = 4 }

/// <summary>What the user chose in the desktop's screen-sharing dialog.</summary>
internal sealed record PortalStream(uint NodeId, (int X, int Y)? Position, (int Width, int Height)? Size, uint SourceType, PortalCursor Cursor);

/// <summary>
/// A session with the XDG desktop portal's ScreenCast interface, the only way to capture a Wayland desktop.
/// The desktop shows its own dialog to choose the monitor or window; the result is a PipeWire stream that
/// lives as long as this object.
/// </summary>
internal sealed class ScreenCastPortal : IDisposable
{
    private const string Service = "org.freedesktop.portal.Desktop", ObjectPath = "/org/freedesktop/portal/desktop",
        ScreenCast = "org.freedesktop.portal.ScreenCast", Request = "org.freedesktop.portal.Request", Session = "org.freedesktop.portal.Session";

    private readonly DBusConnection _bus;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(uint Code, Dictionary<string, VariantValue> Results)>> _responses = new();
    private string? _session;
    private static int _token;

    public event Action? SessionClosed;

    private ScreenCastPortal(DBusConnection bus) => _bus = bus;

    /// <summary>Whether a ScreenCast portal is running (or can be started) on this desktop.</summary>
    public static async Task<(uint Version, uint SourceTypes, uint CursorModes)?> ProbeAsync()
    {
        if (DBusAddress.Session is not { } address) return null;
        try
        {
            using var bus = new DBusConnection(address);
            await bus.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            async Task<uint> Get(string p) { try { return await GetPropertyAsync(bus, p).WaitAsync(TimeSpan.FromSeconds(10)); } catch (DBusErrorReplyException) { return 0; } }
            var version = await Get("version");
            return version == 0 ? null : (version, await Get("AvailableSourceTypes"), await Get("AvailableCursorModes"));
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or IOException or System.Net.Sockets.SocketException) { return null; }
    }

    private static Task<uint> GetPropertyAsync(DBusConnection bus, string property)
    {
        MessageBuffer message;
        using (var w = bus.GetMessageWriter())
        {
            w.WriteMethodCallHeader(Service, ObjectPath, "org.freedesktop.DBus.Properties", "Get", "ss");
            w.WriteString(ScreenCast);
            w.WriteString(property);
            message = w.CreateMessage();
        }
        return bus.CallMethodAsync(message, static (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetUInt32());
    }

    /// <summary>
    /// Shows the desktop's picker and waits for the user. Throws <see cref="OperationCanceledException"/> if they cancel.
    /// With <paramref name="cursorWanted"/> the desktop draws the cursor itself if it can't report its position.
    /// </summary>
    public static async Task<(ScreenCastPortal Portal, PortalStream Stream)> OpenAsync(bool window, bool cursorWanted, CancellationToken ct)
    {
        var bus = new DBusConnection(DBusAddress.Session ?? throw new PlatformNotSupportedException("There is no D-Bus session bus."));
        var portal = new ScreenCastPortal(bus);
        try { return (portal, await portal.StartAsync(window, cursorWanted, ct)); }
        catch (DBusErrorReplyException ex)
        {
            portal.Dispose();
            throw new InvalidOperationException($"The desktop's screen-sharing portal failed: {ex.Message}. Install the xdg-desktop-portal backend for your desktop (e.g. xdg-desktop-portal-gnome, -kde or -wlr).", ex);
        }
        catch { portal.Dispose(); throw; }
    }

    private async Task<PortalStream> StartAsync(bool window, bool cursorWanted, CancellationToken ct)
    {
        await _bus.ConnectAsync();
        // Subscribe before the first call: a portal may answer before the method call returns.
        await _bus.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Interface = Request, Member = "Response" },
            static (Message m, object? _) =>
            {
                var r = m.GetBodyReader();
                return (Path: m.PathAsString ?? "", Code: r.ReadUInt32(), Results: r.ReadDictionaryOfStringToVariantValue());
            },
            n =>
            {
                if (n.HasValue) Pending(n.Value.Path).TrySetResult((n.Value.Code, n.Value.Results));
                else if (n.Exception is { } ex) foreach (var p in _responses.Values) p.TrySetException(ex);
            }, false, ObserverFlags.None, null);
        await _bus.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Interface = Session, Member = "Closed" },
            static (Message m, object? _) => m.PathAsString ?? "",
            n => { if (n.HasValue && n.Value == _session) SessionClosed?.Invoke(); }, false, ObserverFlags.None, null);

        var modes = await GetPropertyAsync(_bus, "AvailableCursorModes");
        // Metadata keeps the cursor out of the picture but tells us where it is, which gives the mouse track.
        var cursor = (modes & (uint)PortalCursor.Metadata) != 0 ? PortalCursor.Metadata : PortalCursor.Hidden;
        if (cursor == PortalCursor.Hidden && cursorWanted && (modes & (uint)PortalCursor.Embedded) != 0) cursor = PortalCursor.Embedded;

        var results = await CallAsync("CreateSession", null, new() { ["session_handle_token"] = NextToken() }, ct);
        _session = results["session_handle"].GetString();
        await CallAsync("SelectSources", _session, new()
        {
            ["types"] = window ? 2u : 1u,
            ["multiple"] = false,
            ["cursor_mode"] = (uint)cursor,
        }, ct);
        results = await CallAsync("Start", _session, [], ct, parentWindow: true);

        var streams = results["streams"];
        if (streams.Count == 0) throw new InvalidOperationException("The desktop returned no stream to record.");
        var s = streams.GetItem(0);
        var props = s.GetItem(1).GetDictionary<string, VariantValue>();
        (int, int)? Pair(string key) => props.TryGetValue(key, out var v) ? (v.GetItem(0).GetInt32(), v.GetItem(1).GetInt32()) : null;
        return new PortalStream(s.GetItem(0).GetUInt32(), Pair("position"), Pair("size"),
            props.TryGetValue("source_type", out var t) ? t.GetUInt32() : 0, cursor);
    }

    private static string NextToken() => $"screenrecorder_{Environment.ProcessId}_{Interlocked.Increment(ref _token)}";

    private TaskCompletionSource<(uint Code, Dictionary<string, VariantValue> Results)> Pending(string path) =>
        _responses.GetOrAdd(path, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    /// <summary>Calls a portal method and waits for the Response signal of the request it returns.</summary>
    private async Task<Dictionary<string, VariantValue>> CallAsync(string method, string? session, Dictionary<string, VariantValue> options, CancellationToken ct, bool parentWindow = false)
    {
        options["handle_token"] = NextToken();
        MessageBuffer message;
        using (var w = _bus.GetMessageWriter())
        {
            w.WriteMethodCallHeader(Service, ObjectPath, ScreenCast, method, session is null ? "a{sv}" : parentWindow ? "osa{sv}" : "oa{sv}");
            if (session is not null) w.WriteObjectPath(session);
            if (parentWindow) w.WriteString("");
            w.WriteDictionary(options);
            message = w.CreateMessage();
        }
        var path = await _bus.CallMethodAsync(message, static (Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString());
        var (code, results) = await Pending(path).Task.WaitAsync(ct);
        _responses.TryRemove(path, out _);
        return code switch
        {
            0 => results,
            1 => throw new OperationCanceledException("Screen sharing was cancelled in the desktop's dialog."),
            _ => throw new InvalidOperationException($"The desktop's screen-sharing portal ended the request ({method}, code {code})."),
        };
    }

    /// <summary>A connection to PipeWire that can only see this session's streams.</summary>
    public Task<SafeFileHandle> OpenPipeWireRemoteAsync()
    {
        MessageBuffer message;
        using (var w = _bus.GetMessageWriter())
        {
            w.WriteMethodCallHeader(Service, ObjectPath, ScreenCast, "OpenPipeWireRemote", "oa{sv}");
            w.WriteObjectPath(_session!);
            w.WriteDictionary(new Dictionary<string, VariantValue>());
            message = w.CreateMessage();
        }
        return _bus.CallMethodAsync(message, static (Message m, object? _) => m.GetBodyReader().ReadHandle<SafeFileHandle>()
            ?? throw new InvalidOperationException("The portal returned no PipeWire connection."));
    }

    // Closing the bus connection ends the portal session.
    public void Dispose() => _bus.Dispose();
}
