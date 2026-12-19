using System.Buffers.Binary;

namespace ScreenRecorder.Platform.Linux.Wayland;

/// <summary>Builds and reads the few SPA PODs (PipeWire's binary parameter format) a capture stream needs.</summary>
internal static class SpaPod
{
    // spa_type
    private const uint TBool = 2, TId = 3, TInt = 4, TRectangle = 10, TFraction = 11, TObject = 15, TChoice = 19;
    private const uint ChoiceRange = 1, ChoiceEnum = 3, ChoiceFlags = 4;
    // objects and param ids
    public const uint ObjectFormat = 0x40003, ObjectBuffers = 0x40004, ObjectMeta = 0x40005;
    public const uint ParamEnumFormat = 3, ParamFormat = 4, ParamBuffers = 5, ParamMeta = 6;
    // format keys
    public const uint KeyMediaType = 1, KeyMediaSubtype = 2, KeyVideoFormat = 0x20001, KeyVideoSize = 0x20003, KeyVideoFramerate = 0x20004, KeyVideoMaxFramerate = 0x20005;
    // spa_video_format
    public const uint RGBx = 7, BGRx = 8, RGBA = 11, BGRA = 12;
    // meta types
    public const uint MetaCrop = 2, MetaCursor = 5;

    public sealed class ObjectBuilder(uint type, uint id)
    {
        private readonly MemoryStream _body = new();

        private static void U32(Stream s, uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            s.Write(b);
        }

        private ObjectBuilder Prop(uint key, uint podType, params ReadOnlySpan<uint> body)
        {
            U32(_body, key);
            U32(_body, 0);
            U32(_body, (uint)body.Length * 4);
            U32(_body, podType);
            foreach (var v in body) U32(_body, v);
            while (_body.Length % 8 != 0) _body.WriteByte(0);
            return this;
        }

        /// <summary>Choice body: kind, flags, child size, child type, then the values (default first).</summary>
        private ObjectBuilder Choice(uint key, uint kind, uint childType, int wordsPerValue, params ReadOnlySpan<uint> values) =>
            Prop(key, TChoice, [kind, 0, (uint)wordsPerValue * 4, childType, .. values]);

        public ObjectBuilder Id(uint key, uint v) => Prop(key, TId, v);
        public ObjectBuilder Int(uint key, int v) => Prop(key, TInt, (uint)v);
        public ObjectBuilder EnumId(uint key, uint preferred, params ReadOnlySpan<uint> all) => Choice(key, ChoiceEnum, TId, 1, [preferred, .. all]);
        public ObjectBuilder FlagsInt(uint key, int flags) => Choice(key, ChoiceFlags, TInt, 1, (uint)flags);
        public ObjectBuilder RangeInt(uint key, int def, int min, int max) => Choice(key, ChoiceRange, TInt, 1, (uint)def, (uint)min, (uint)max);
        public ObjectBuilder RangeRectangle(uint key, (uint W, uint H) def, (uint W, uint H) min, (uint W, uint H) max) =>
            Choice(key, ChoiceRange, TRectangle, 2, def.W, def.H, min.W, min.H, max.W, max.H);
        public ObjectBuilder RangeFraction(uint key, (uint N, uint D) def, (uint N, uint D) min, (uint N, uint D) max) =>
            Choice(key, ChoiceRange, TFraction, 2, def.N, def.D, min.N, min.D, max.N, max.D);
        public ObjectBuilder Fraction(uint key, uint n, uint d) => Prop(key, TFraction, n, d);

        public byte[] Build()
        {
            var o = new MemoryStream();
            U32(o, (uint)_body.Length + 8);
            U32(o, TObject);
            U32(o, type);
            U32(o, id);
            _body.WriteTo(o);
            return o.ToArray();
        }
    }

    /// <summary>The words of each property's value in an object pod (for choices, of its first/default value).</summary>
    public static Dictionary<uint, uint[]> ReadObject(ReadOnlySpan<byte> pod)
    {
        var result = new Dictionary<uint, uint[]>();
        if (pod.Length < 16) return result;
        static uint At(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32LittleEndian(s[o..]);
        int end = Math.Min(pod.Length, 8 + (int)At(pod, 0));
        if (At(pod, 4) != TObject) return result;
        for (int o = 16; o + 16 <= end;)
        {
            uint key = At(pod, o), size = At(pod, o + 8), type = At(pod, o + 12);
            int body = o + 16;
            if (size > end - body) break;
            var value = pod.Slice(body, (int)size);
            if (type == TChoice && size >= 16)
            {
                uint child = At(value, 8);
                value = value.Slice(16, (int)Math.Min(child, size - 16));
            }
            var words = new uint[value.Length / 4];
            for (int i = 0; i < words.Length; i++) words[i] = At(value, i * 4);
            result[key] = words;
            o = body + (int)((size + 7) & ~7u);
        }
        return result;
    }
}
