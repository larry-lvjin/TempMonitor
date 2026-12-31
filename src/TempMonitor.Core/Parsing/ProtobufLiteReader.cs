using System.Buffers.Binary;
using System.Text;

namespace TempMonitor.Core.Parsing;

public enum ProtobufWireType
{
    Varint = 0,
    Fixed64 = 1,
    LengthDelimited = 2,
    Fixed32 = 5
}

public readonly record struct ProtobufValue(
    ProtobufWireType WireType,
    ulong VarintValue,
    double DoubleValue,
    float FloatValue,
    byte[]? BytesValue)
{
    public double AsDouble() => WireType switch
    {
        ProtobufWireType.Fixed64 => DoubleValue,
        ProtobufWireType.Fixed32 => FloatValue,
        ProtobufWireType.Varint => VarintValue,
        _ => 0.0
    };

    public string AsUtf8String() => BytesValue is null ? string.Empty : Encoding.UTF8.GetString(BytesValue);
}

public sealed class ProtobufMessage
{
    public Dictionary<int, List<ProtobufValue>> Fields { get; } = new();

    public bool ContainsField(int fieldNumber) =>
        Fields.TryGetValue(fieldNumber, out var list) && list.Count > 0;

    public ProtobufValue? First(int fieldNumber) =>
        Fields.TryGetValue(fieldNumber, out var list) && list.Count > 0 ? list[0] : null;

    public ulong? FirstVarint(int fieldNumber)
    {
        var val = First(fieldNumber);
        return val is { WireType: ProtobufWireType.Varint } v ? v.VarintValue : null;
    }

    public double? FirstNumber(int fieldNumber)
    {
        var val = First(fieldNumber);
        if (val is null) return null;
        return val.Value.WireType is ProtobufWireType.Fixed32 or ProtobufWireType.Fixed64 or ProtobufWireType.Varint
            ? val.Value.AsDouble()
            : null;
    }

    public byte[]? FirstBytes(int fieldNumber)
    {
        var val = First(fieldNumber);
        return val is { WireType: ProtobufWireType.LengthDelimited } v ? v.BytesValue : null;
    }

    public string? FirstString(int fieldNumber)
    {
        var bytes = FirstBytes(fieldNumber);
        return bytes is { Length: > 0 } ? Encoding.UTF8.GetString(bytes) : null;
    }

    public ProtobufMessage Child(int fieldNumber)
    {
        var bytes = FirstBytes(fieldNumber);
        return bytes is { Length: > 0 } ? ProtobufLiteReader.Parse(bytes) : new ProtobufMessage();
    }

    public IReadOnlyList<byte[]> RepeatedBytes(int fieldNumber)
    {
        if (!Fields.TryGetValue(fieldNumber, out var list)) return Array.Empty<byte[]>();
        var result = new List<byte[]>(list.Count);
        foreach (var item in list)
        {
            if (item.WireType == ProtobufWireType.LengthDelimited && item.BytesValue is not null)
            {
                result.Add(item.BytesValue);
            }
        }
        return result;
    }
}

/// <summary>
/// Minimal schema-less protobuf wire-format decoder for Fluke *.gpbenc files.
/// Mirrors the wire decoding logic validated against Fluke TiS75+/Ti300/Ti480P .is2 archives.
/// </summary>
public static class ProtobufLiteReader
{
    public static ProtobufMessage Parse(ReadOnlySpan<byte> buffer)
    {
        var message = new ProtobufMessage();
        int pos = 0;
        int end = buffer.Length;

        while (pos < end)
        {
            if (!TryReadVarint(buffer, ref pos, out ulong tag))
                break;

            int fieldNumber = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);
            if (fieldNumber <= 0)
                break;

            ProtobufValue value;
            switch (wireType)
            {
                case 0: // Varint
                    if (!TryReadVarint(buffer, ref pos, out ulong varint))
                        return message;
                    value = new ProtobufValue(ProtobufWireType.Varint, varint, 0, 0, null);
                    break;

                case 1: // 64-bit
                    if (pos + 8 > end)
                        return message;
                    double dbl = BinaryPrimitives.ReadDoubleLittleEndian(buffer.Slice(pos, 8));
                    ulong u64 = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(pos, 8));
                    pos += 8;
                    value = new ProtobufValue(ProtobufWireType.Fixed64, u64, dbl, 0, null);
                    break;

                case 2: // Length-delimited
                    if (!TryReadVarint(buffer, ref pos, out ulong lenU64) || lenU64 > (ulong)(end - pos))
                        return message;
                    int len = (int)lenU64;
                    var bytes = buffer.Slice(pos, len).ToArray();
                    pos += len;
                    value = new ProtobufValue(ProtobufWireType.LengthDelimited, 0, 0, 0, bytes);
                    break;

                case 5: // 32-bit
                    if (pos + 4 > end)
                        return message;
                    float flt = BinaryPrimitives.ReadSingleLittleEndian(buffer.Slice(pos, 4));
                    uint u32 = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(pos, 4));
                    pos += 4;
                    value = new ProtobufValue(ProtobufWireType.Fixed32, u32, 0, flt, null);
                    break;

                default:
                    return message;
            }

            if (!message.Fields.TryGetValue(fieldNumber, out var list))
            {
                list = new List<ProtobufValue>();
                message.Fields[fieldNumber] = list;
            }
            list.Add(value);
        }

        return message;
    }

    /// <summary>
    /// Fast extraction of unpacked repeated varint fields (such as CalTempDataRex field 4.4 LUT and 4.11 pixels).
    /// </summary>
    public static Dictionary<int, long[]> ParseVarintFields(ReadOnlySpan<byte> buffer)
    {
        var buckets = new Dictionary<int, List<long>>();
        int pos = 0;
        int end = buffer.Length;

        while (pos < end)
        {
            if (!TryReadVarint(buffer, ref pos, out ulong tag))
                break;

            int fieldNumber = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);
            if (fieldNumber <= 0)
                break;

            if (wireType == 0)
            {
                if (!TryReadVarint(buffer, ref pos, out ulong raw))
                    break;
                if (!buckets.TryGetValue(fieldNumber, out var list))
                {
                    list = new List<long>();
                    buckets[fieldNumber] = list;
                }
                list.Add(unchecked((long)raw));
            }
            else if (wireType == 1)
            {
                if (pos + 8 > end) break;
                pos += 8;
            }
            else if (wireType == 2)
            {
                if (!TryReadVarint(buffer, ref pos, out ulong len) || len > (ulong)(end - pos))
                    break;
                pos += (int)len;
            }
            else if (wireType == 5)
            {
                if (pos + 4 > end) break;
                pos += 4;
            }
            else
            {
                break;
            }
        }

        var result = new Dictionary<int, long[]>(buckets.Count);
        foreach (var kv in buckets)
        {
            result[kv.Key] = kv.Value.ToArray();
        }
        return result;
    }

    public static long ZigZag(ulong value) =>
        (long)(value >> 1) ^ -(long)(value & 1UL);

    public static long Signed(ulong value) => unchecked((long)value);

    public static bool TryReadVarint(ReadOnlySpan<byte> buffer, ref int pos, out ulong value)
    {
        value = 0;
        int shift = 0;
        while (pos < buffer.Length)
        {
            byte b = buffer[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return true;

            shift += 7;
            if (shift > 63)
                return false;
        }
        return false;
    }
}
