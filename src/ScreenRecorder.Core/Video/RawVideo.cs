using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Video;

public enum RawPixelFormat { Yuy2, Nv12 }

/// <summary>Uncompressed camera frames as stored on disk: tightly packed, each followed by a trailer and padded to 4096 bytes.</summary>
public sealed record RawVideoFormat(RawPixelFormat Pixels, int Width, int Height, bool Bt709, bool FullRange)
{
    /// <summary>Disk sector alignment for unbuffered writes.</summary>
    public const int Alignment = 4096;
    internal const int TrailerBytes = 24;

    [JsonIgnore] public int RowBytes => Pixels == RawPixelFormat.Yuy2 ? Width * 2 : Width;
    /// <summary>Rows of <see cref="RowBytes"/>, including NV12's colour rows.</summary>
    [JsonIgnore] public int Rows => Pixels == RawPixelFormat.Yuy2 ? Height : Height * 3 / 2;
    [JsonIgnore] public int FrameBytes => RowBytes * Rows;
    [JsonIgnore] public int StoredBytes => (FrameBytes + TrailerBytes + Alignment - 1) / Alignment * Alignment;

    /// <summary>Above 4K30, converting and encoding a camera live needs more memory bandwidth than many PCs have.</summary>
    public static bool NeededFor(int width, int height, double fps) => width * (double)height * fps > 250e6;

    /// <summary>Disk use in bytes per second, for the usual 4:2:2 camera format.</summary>
    public static double BytesPerSecond(int width, int height, double fps) => width * 2.0 * height * fps;
}

/// <summary>What is needed to encode a raw file, saved next to it as <c>.raw.json</c>.</summary>
public sealed record RawTake
{
    public required RawVideoFormat Format { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required string FrameRate { get; init; }
    public required string EncoderPreset { get; init; }
    public required string StartTimecode { get; init; }
    public required DateTime CreationUtc { get; init; }
    public required string Title { get; init; }
    /// <summary>File name of the encoded video, in the same folder.</summary>
    public required string OutputFile { get; init; }
    /// <summary>Clock ticks of frame 0, and their rate. Stored frames carry their arrival time on the same clock.</summary>
    public required long T0 { get; init; }
    public required long Frequency { get; init; }
    /// <summary>Null if the recording never ended properly; the video then runs to the last picture.</summary>
    public long? DurationTicks { get; init; }

    public const string Extension = ".raw.json";
    public static string DataFile(string takeFile) => takeFile[..^".json".Length];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    public void Save(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    public static RawTake Load(string path) => JsonSerializer.Deserialize<RawTake>(File.ReadAllText(path), Json) ?? throw new InvalidDataException($"{path} is empty.");
}

/// <summary>
/// Streams camera frames to disk with one copy each: into an aligned buffer, which the disk then reads directly.
/// Never blocks the camera; a frame is dropped if the disk is so far behind that every buffer is waiting.
/// </summary>
public sealed unsafe class RawFrameWriter : IDisposable
{
    internal const long Magic = 0x31305752_52454353; // "SCERRW01"
    /// <summary>Space that is always left free.</summary>
    public const long Reserve = 20L << 30;

    private readonly RawVideoFormat _format;
    private readonly string _path;
    private readonly long _chunk;
    private readonly Func<long> _freeBytes;
    private readonly BlockingCollection<nint> _free = new(new ConcurrentBag<nint>());
    private readonly BlockingCollection<(nint Buffer, long Index)> _queue = new(new ConcurrentQueue<(nint, long)>());
    private readonly List<nint> _buffers = [];
    private readonly List<Thread> _threads = [];
    private readonly SafeFileHandle _file;
    private readonly object _lock = new(), _growLock = new();
    private long _allocated;
    private long _limit = long.MaxValue;
    private bool _closed;
    private volatile string? _error;

    /// <summary>Frames accepted so far; they're all on disk after <see cref="Finish"/>.</summary>
    public long Frames { get; private set; }
    public long Dropped { get; private set; }
    public string? Error => _error;

    public RawFrameWriter(string path, RawVideoFormat format, int buffers = 24, int writers = 4, long chunkBytes = 4L << 30, Func<long>? freeBytes = null)
    {
        _format = format;
        _path = path;
        _chunk = Math.Max(1, chunkBytes / format.StoredBytes) * format.StoredBytes;
        _freeBytes = freeBytes ?? (() => FreeBytes(path));
        _file = Open(FileMode.Create);
        try { if (!Grow()) throw new IOException("There is not enough free disk space."); }
        catch { _file.Dispose(); File.Delete(path); throw; }
        for (int i = 0; i < buffers; i++)
        {
            var b = (nint)NativeMemory.AlignedAlloc((nuint)format.StoredBytes, RawVideoFormat.Alignment);
            new Span<byte>((void*)b, format.StoredBytes).Clear(); // also makes the memory resident before it's needed
            _buffers.Add(b);
            _free.Add(b);
        }
        for (int i = 0; i < writers; i++)
        {
            var t = new Thread(Write) { IsBackground = true, Name = $"Raw video writer {i + 1}", Priority = ThreadPriority.AboveNormal };
            _threads.Add(t);
            t.Start();
        }
    }

    public static long FreeBytes(string path) => new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(Path.GetFullPath(path))! : Path.GetDirectoryName(Path.GetFullPath(path))!).AvailableFreeSpace;

    // Unbuffered on Windows: going through the file cache would copy every frame again.
    private SafeFileHandle Open(FileMode mode) => File.OpenHandle(_path, mode, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete,
        OperatingSystem.IsWindows() ? (FileOptions)0x20000000 : FileOptions.None);

    /// <summary>Extends the file ahead of the writes, as writing past the end of a file is slow. False when the disk is nearly full.</summary>
    private bool Grow()
    {
        if (_freeBytes() < Reserve + _chunk) return false;
        RandomAccess.SetLength(_file, _allocated + _chunk);
        _allocated += _chunk;
        return true;
    }

    /// <summary>Copies one frame and queues it. <paramref name="pixels"/> is the top row; NV12's colour rows follow the picture.</summary>
    public bool TryWrite(nint pixels, int pitch, long ticks)
    {
        lock (_lock)
        {
            if (_closed || _error is not null) return false;
            if ((Frames + 1) * _format.StoredBytes > Volatile.Read(ref _limit))
            {
                _error = "The disk is nearly full, so the camera recording stopped early.";
                return false;
            }
            if (!_free.TryTake(out var buffer)) { Dropped++; return false; }
            int row = _format.RowBytes;
            if (pitch == row) Buffer.MemoryCopy((void*)pixels, (void*)buffer, _format.FrameBytes, _format.FrameBytes);
            else for (int y = 0; y < _format.Rows; y++) Buffer.MemoryCopy((void*)(pixels + (nint)y * pitch), (void*)(buffer + (nint)y * row), row, row);
            var trailer = new Span<byte>((void*)(buffer + _format.FrameBytes), RawVideoFormat.TrailerBytes);
            BinaryPrimitives.WriteInt64LittleEndian(trailer, Magic);
            BinaryPrimitives.WriteInt64LittleEndian(trailer[8..], Frames);
            BinaryPrimitives.WriteInt64LittleEndian(trailer[16..], ticks);
            _queue.Add((buffer, Frames++));
            return true;
        }
    }

    private void Write()
    {
        try
        {
            using var file = Open(FileMode.Open); // writes through one handle would wait for each other
            foreach (var (buffer, index) in _queue.GetConsumingEnumerable())
            {
                long offset = index * _format.StoredBytes;
                lock (_growLock)
                {
                    // Half a chunk ahead, so that what is already queued still fits when the disk is full.
                    while (_limit == long.MaxValue && offset + _format.StoredBytes > _allocated - _chunk / 2)
                        if (!Grow()) Volatile.Write(ref _limit, _allocated);
                }
                RandomAccess.Write(file, new ReadOnlySpan<byte>((void*)buffer, _format.StoredBytes), offset);
                _free.Add(buffer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _error ??= "Writing the camera to disk failed: " + ex.Message;
        }
    }

    /// <summary>Waits for the last writes and trims the file.</summary>
    public void Finish()
    {
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
        }
        _queue.CompleteAdding();
        foreach (var t in _threads) t.Join();
        try { RandomAccess.SetLength(_file, Math.Min(_allocated, Frames * _format.StoredBytes)); }
        catch (IOException ex) { _error ??= ex.Message; }
        _file.Dispose();
        foreach (var b in _buffers) NativeMemory.AlignedFree((void*)b);
        _buffers.Clear();
    }

    public void Dispose() => Finish();
}

/// <summary>Reads back what <see cref="RawFrameWriter"/> wrote, also after a crash.</summary>
public sealed class RawFrameReader : IDisposable
{
    private readonly RawVideoFormat _format;
    private readonly SafeFileHandle _file;
    /// <summary>File positions and arrival times of the complete frames, by time.</summary>
    private readonly List<(long Offset, long Ticks)> _frames = [];

    public int Count => _frames.Count;
    public long Ticks(int index) => _frames[index].Ticks;

    public RawFrameReader(string path, RawVideoFormat format)
    {
        _format = format;
        _file = File.OpenHandle(path);
        long slots = RandomAccess.GetLength(_file) / format.StoredBytes;
        Span<byte> trailer = stackalloc byte[RawVideoFormat.TrailerBytes];
        for (long i = 0; i < slots; i++)
        {
            long offset = i * format.StoredBytes;
            // A slot that was never written (crash, failed write) has no valid trailer.
            if (RandomAccess.Read(_file, trailer, offset + format.FrameBytes) == trailer.Length
                && BinaryPrimitives.ReadInt64LittleEndian(trailer) == RawFrameWriter.Magic && BinaryPrimitives.ReadInt64LittleEndian(trailer[8..]) == i)
                _frames.Add((offset, BinaryPrimitives.ReadInt64LittleEndian(trailer[16..])));
        }
    }

    public void Read(int index, Span<byte> destination)
    {
        destination = destination[.._format.FrameBytes];
        for (int done = 0; done < destination.Length;)
        {
            int n = RandomAccess.Read(_file, destination[done..], _frames[index].Offset + done);
            if (n == 0) throw new EndOfStreamException();
            done += n;
        }
    }

    public void Dispose() => _file.Dispose();
}

/// <summary>Camera YCbCr → BGRA, rows in parallel.</summary>
public static unsafe class RawConverter
{
    /// <summary>16.16 fixed-point factors.</summary>
    private readonly record struct Factors(int Black, int Cy, int Rv, int Bu, int Gu, int Gv);

    private static Factors FactorsOf(RawVideoFormat f)
    {
        double kr = f.Bt709 ? 0.2126 : 0.299, kb = f.Bt709 ? 0.0722 : 0.114, kg = 1 - kr - kb;
        double ys = f.FullRange ? 1 : 255.0 / 219, cs = f.FullRange ? 1 : 255.0 / 224;
        return new(f.FullRange ? 0 : 16, Fix(ys), Fix(2 * (1 - kr) * cs), Fix(2 * (1 - kb) * cs), Fix(2 * (1 - kb) * kb / kg * cs), Fix(2 * (1 - kr) * kr / kg * cs));

        static int Fix(double v) => (int)Math.Round(v * 65536);
    }

    private static byte Clamp(int v) => (byte)((uint)v <= 255 ? v : v < 0 ? 0 : 255);

    /// <summary>A small picture from every <paramref name="step"/>th pixel, for a preview. The size is the format's divided by step.</summary>
    public static void Shrink(RawVideoFormat f, nint pixels, int pitch, int step, Span<byte> bgra)
    {
        var (black, cy, rv, bu, gu, gv) = FactorsOf(f);
        int w = f.Width / step, h = f.Height / step;
        if (bgra.Length < w * h * 4) throw new ArgumentException("Buffer too small.");
        bool yuy2 = f.Pixels == RawPixelFormat.Yuy2;
        fixed (byte* d = bgra)
            for (int y = 0; y < h; y++)
            {
                byte* luma = (byte*)pixels + (long)y * step * pitch;
                byte* chroma = yuy2 ? luma + 1 : (byte*)pixels + (long)(f.Height + y * step / 2) * pitch;
                byte* o = d + (long)y * w * 4;
                for (int x = 0; x < w; x++, o += 4)
                {
                    int sx = x * step, pair = sx / 2 * (yuy2 ? 4 : 2);
                    int l = (luma[yuy2 ? sx * 2 : sx] - black) * cy + 32768, u = chroma[pair] - 128, v = chroma[pair + (yuy2 ? 2 : 1)] - 128;
                    o[0] = Clamp((l + bu * u) >> 16);
                    o[1] = Clamp((l - gu * u - gv * v) >> 16);
                    o[2] = Clamp((l + rv * v) >> 16);
                    o[3] = 255;
                }
            }
    }

    public static void ToBgra(RawVideoFormat f, ReadOnlySpan<byte> source, Span<byte> bgra)
    {
        if (source.Length < f.FrameBytes || bgra.Length < f.Width * f.Height * 4) throw new ArgumentException("Buffer too small.");
        var (black, cy, rv, bu, gu, gv) = FactorsOf(f);
        int w = f.Width, h = f.Height;
        bool yuy2 = f.Pixels == RawPixelFormat.Yuy2;
        fixed (byte* sp = source)
        fixed (byte* dp = bgra)
        {
            nint s = (nint)sp, d = (nint)dp;
            Parallel.For(0, h, y =>
            {
                byte* luma = (byte*)s + (long)y * f.RowBytes;
                byte* chroma = yuy2 ? luma + 1 : (byte*)s + (long)(h + y / 2) * w;
                byte* o = (byte*)d + (long)y * w * 4;
                int lumaStep = yuy2 ? 2 : 1, uStep = yuy2 ? 4 : 2, vAt = yuy2 ? 2 : 1;
                for (int x = 0; x < w; x += 2, chroma += uStep)
                {
                    int u = chroma[0] - 128, v = chroma[vAt] - 128;
                    int r = rv * v + 32768, g = 32768 - gu * u - gv * v, b = bu * u + 32768;
                    for (int i = 0; i < 2; i++, luma += lumaStep, o += 4)
                    {
                        int l = (*luma - black) * cy;
                        o[0] = Clamp((l + b) >> 16);
                        o[1] = Clamp((l + g) >> 16);
                        o[2] = Clamp((l + r) >> 16);
                        o[3] = 255;
                    }
                }
            });
        }
    }
}

public sealed record RawEncodeResult(string File, long Frames, long Repeated, string Encoder);

/// <summary>Turns a raw take into the video it would have been if it had been encoded live.</summary>
public static class RawEncoder
{
    /// <summary>
    /// Encodes <paramref name="takeFile"/> (<see cref="RawTake"/>) and deletes the raw files once every frame is in the video.
    /// Throws if anything goes wrong; the raw files are then kept.
    /// </summary>
    public static RawEncodeResult Encode(string takeFile, Func<RawVideoEncodeJob, IVideoFrameSink> createSink, Action<double>? progress = null, CancellationToken ct = default)
    {
        var take = RawTake.Load(takeFile);
        var data = RawTake.DataFile(takeFile);
        var rate = FrameRate.Parse(take.FrameRate);
        if (!Timecode.TryParse(take.StartTimecode, out var start)) throw new InvalidDataException($"{takeFile}: bad timecode.");
        var output = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(takeFile))!, Path.GetFileName(take.OutputFile));
        var job = new RawVideoEncodeJob(take.Width, take.Height, rate, EncoderPreset.ById(take.EncoderPreset), start, take.CreationUtc, take.Title, output, Live: false);

        long repeated = 0, count;
        string encoder;
        using (var reader = new RawFrameReader(data, take.Format))
        {
            if (reader.Count == 0) throw new InvalidDataException("The camera delivered no pictures.");
            count = rate.FrameCountForDuration(take.DurationTicks ?? reader.Ticks(reader.Count - 1) - take.T0 + 1, take.Frequency);
            using var sink = createSink(job);
            sink.Start();
            try
            {
                var raw = new byte[take.Format.FrameBytes];
                var native = new byte[take.Format.Width * take.Format.Height * 4];
                bool scale = take.Format.Width != take.Width || take.Format.Height != take.Height;
                var frame = scale ? new byte[take.Width * take.Height * 4] : native;
                int current = 0, written = -1;
                for (long n = 0; n < count; n++)
                {
                    ct.ThrowIfCancellationRequested();
                    // The newest picture at the frame's time, as in a live recording.
                    long target = take.T0 + rate.TicksForFrame(n, take.Frequency);
                    while (current + 1 < reader.Count && reader.Ticks(current + 1) <= target) current++;
                    if (current == written)
                    {
                        sink.RepeatFrame();
                        repeated++;
                    }
                    else
                    {
                        reader.Read(current, raw);
                        RawConverter.ToBgra(take.Format, raw, native);
                        if (scale) BgraScaler.Letterbox(native, take.Format.Width, take.Format.Height, take.Format.Width * 4, frame, take.Width, take.Height);
                        sink.WriteFrame(frame);
                        written = current;
                    }
                    if (n % 30 == 0) progress?.Invoke((double)n / count);
                }
                if (!sink.Complete(TimeSpan.FromMinutes(30))) throw new InvalidOperationException("The encoder did not finish.");
            }
            catch
            {
                sink.Abort();
                throw;
            }
            if (sink.Error is { } error) throw new InvalidOperationException(error);
            if (sink.FramesEncoded != count) throw new InvalidOperationException($"Only {sink.FramesEncoded} of {count} frames were encoded.");
            encoder = sink.Description;
        }
        if (new FileInfo(output) is not { Exists: true, Length: > 0 }) throw new InvalidOperationException("The encoder wrote no file.");
        File.Delete(data);
        File.Delete(takeFile);
        progress?.Invoke(1);
        return new RawEncodeResult(output, count, repeated, encoder);
    }
}
