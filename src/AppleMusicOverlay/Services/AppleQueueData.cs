using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace AppleMusicOverlay.Services;

internal readonly record struct AppleQueueState(ulong Current, ulong Next);

// Read only the envelope, section types and first item IDs. No song metadata is
// persisted. Bound every offset and count before indexing the binary plist.
internal sealed class AppleQueueData
{
    private readonly byte[] _bytes;
    private readonly int _table, _count, _offsetSize, _refSize, _root;
    private static InvalidDataException Invalid() => new("Apple Music 队列数据格式不兼容。");

    internal AppleQueueData(byte[] bytes) : this(bytes, false) { }

    private AppleQueueData(byte[] bytes, bool preferences)
    {
        _bytes = bytes;
        if (bytes.Length < 40 || !bytes.AsSpan(0, 8).SequenceEqual("bplist00"u8)) throw Invalid();
        _offsetSize = bytes[^26];
        _refSize = bytes[^25];
        _count = checked((int)Read(bytes.Length - 24, 8));
        _table = checked((int)Read(bytes.Length - 8, 8));
        if (_offsetSize is < 1 or > 8 || _refSize is < 1 or > 8 || _count < 1 || _table < 8
            || _table + (long)_count * _offsetSize > bytes.Length - 32) throw Invalid();
        _root = ObjectAt(checked((int)Read(bytes.Length - 16, 8)));
        if (preferences) return;
        long error = unchecked((long)Integer(Field(_root, "err")));
        if (error != 0) throw new InvalidOperationException($"Apple Music 服务返回错误 {error}。请确认客户端已完成启动。");
    }

    internal static double ReadVolume(byte[] bytes)
    {
        var p = new AppleQueueData(bytes, true);
        int at = p.Field(p._root, "volumeWSG");
        double value = bytes[at] switch
        {
            0x22 => BitConverter.UInt32BitsToSingle((uint)p.Read(at + 1, 4)),
            0x23 => BitConverter.UInt64BitsToDouble(p.Read(at + 1, 8)),
            0x10 => p.Integer(at),
            _ => throw Invalid()
        };
        return value is >= 0 and <= 1 ? value : throw Invalid();
    }

    internal AppleQueueState Queue()
    {
        int response = Field(_root, "responseDict");
        int sections = FindField(response, "Sections");
        // During cold start an empty queue can contain just the autoplay flags.
        if (sections == 0)
        {
            if (FindField(response, "AutoPlaySupported") != 0) return default;
            throw Invalid();
        }
        var (at, size) = Block(sections, 10, _refSize);
        if (size > 128) throw Invalid();
        ulong current = 0, next = 0;
        for (int i = 0; i < size; ++i)
        {
            int section = Ref(at + i * _refSize);
            string kind = Text(Field(section, "kind"));
            if (kind is not ("current" or "main" or "manual" or "other")) continue;
            var (items, count) = Block(Field(section, "items"), 10, _refSize);
            if (count == 0) continue;
            ulong id = Integer(Field(Ref(items), "pqiID"));
            if (id == 0) throw Invalid();
            if (kind == "current") current = id;
            else if (next == 0) next = id;
        }
        return new(current, next);
    }

    private ulong Read(int at, int width)
    {
        if (width is < 1 or > 8 || at < 0 || at > _bytes.Length - width) throw Invalid();
        if (width == 8) return BinaryPrimitives.ReadUInt64BigEndian(_bytes.AsSpan(at, 8));
        ulong value = 0;
        for (int i = 0; i < width; i++) value = (value << 8) | _bytes[at + i];
        return value;
    }

    private int ObjectAt(int index)
    {
        if (index < 0 || index >= _count) throw Invalid();
        int at = checked((int)Read(_table + index * _offsetSize, _offsetSize));
        return at >= 8 && at < _table ? at : throw Invalid();
    }

    private int Ref(int at) => ObjectAt(checked((int)Read(at, _refSize)));

    private ulong Integer(int at)
    {
        int marker = _bytes[at];
        if (marker is < 0x10 or > 0x13) throw Invalid();
        return Read(at + 1, 1 << (marker & 15));
    }

    private (int At, int Count) Block(int at, int type, int stride)
    {
        int marker = _bytes[at++];
        if ((marker >> 4) != type) throw Invalid();
        int count = marker & 15;
        if (count == 15)
        {
            count = checked((int)Integer(at));
            at += 1 + (1 << (_bytes[at] & 15));
        }
        if (at + (long)stride * count > _table) throw Invalid();
        return (at, count);
    }

    private string Text(int at)
    {
        bool wide = _bytes[at] >> 4 == 6;
        var (start, size) = Block(at, wide ? 6 : 5, wide ? 2 : 1);
        if (size > 512) throw Invalid();
        return wide ? Encoding.BigEndianUnicode.GetString(_bytes, start, size * 2)
                    : Encoding.ASCII.GetString(_bytes, start, size);
    }

    private int Field(int obj, string key)
    {
        int value = FindField(obj, key);
        return value != 0 ? value : throw Invalid();
    }

    private int FindField(int obj, string key)
    {
        var (at, count) = Block(obj, 13, 2 * _refSize);
        if (count > 1024) throw Invalid();
        for (int i = 0; i < count; ++i)
            if (Text(Ref(at + i * _refSize)) == key)
                return Ref(at + (count + i) * _refSize);
        return 0;
    }
}

