// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Buffers.Binary;
using System.Text;

namespace FirefoxNmt.Internal;

/// <summary>
/// Minimal zero-dependency Protobuf binary wire writer for ONNX ModelProto serialization.
/// </summary>
internal sealed class ProtobufWriter
{
    public const int WireVarint = 0;
    public const int WireFixed64 = 1;
    public const int WireLengthDelimited = 2;
    public const int WireFixed32 = 5;

    private readonly MemoryStream _stream;

    public ProtobufWriter(int initialCapacity = 256)
    {
        _stream = new MemoryStream(initialCapacity);
    }

    public byte[] ToArray() => _stream.ToArray();

    public void WriteTag(int fieldNumber, int wireType)
        => WriteVarint((ulong)((fieldNumber << 3) | (wireType & 7)));

    public void WriteVarint(ulong value)
    {
        while (value >= 0x80)
        {
            _stream.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        _stream.WriteByte((byte)value);
    }

    public void WriteInt32(int fieldNumber, int value)
    {
        WriteTag(fieldNumber, WireVarint);
        WriteVarint(unchecked((ulong)(long)value));
    }

    public void WriteInt64(int fieldNumber, long value)
    {
        WriteTag(fieldNumber, WireVarint);
        WriteVarint(unchecked((ulong)value));
    }

    public void WriteFloat(int fieldNumber, float value)
    {
        WriteTag(fieldNumber, WireFixed32);
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buf, value);
        _stream.Write(buf);
    }

    public void WriteString(int fieldNumber, string value)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        WriteTag(fieldNumber, WireLengthDelimited);
        WriteVarint((ulong)byteCount);
        if (byteCount == 0) return;

        if (byteCount <= 512)
        {
            Span<byte> buf = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(value, buf);
            _stream.Write(buf);
        }
        else
        {
            byte[] buf = Encoding.UTF8.GetBytes(value);
            _stream.Write(buf);
        }
    }

    public void WriteBytes(int fieldNumber, ReadOnlySpan<byte> value)
    {
        WriteTag(fieldNumber, WireLengthDelimited);
        WriteVarint((ulong)value.Length);
        _stream.Write(value);
    }

    public void WriteMessage(int fieldNumber, Action<ProtobufWriter> writeBody)
    {
        var nested = new ProtobufWriter();
        writeBody(nested);
        WriteTag(fieldNumber, WireLengthDelimited);
        WriteVarint((ulong)nested._stream.Length);
        nested._stream.Position = 0;
        nested._stream.CopyTo(_stream);
    }

    public void WritePackedInt64(int fieldNumber, ReadOnlySpan<long> values)
    {
        if (values.Length == 0) return;
        var nested = new ProtobufWriter(values.Length * 2);
        foreach (long v in values)
            nested.WriteVarint(unchecked((ulong)v));
        WriteTag(fieldNumber, WireLengthDelimited);
        WriteVarint((ulong)nested._stream.Length);
        nested._stream.Position = 0;
        nested._stream.CopyTo(_stream);
    }
}

/// <summary>
/// Minimal zero-dependency Protobuf binary wire reader for SentencePiece ModelProto parsing.
/// </summary>
internal ref struct ProtobufReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public ProtobufReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _pos = 0;
    }

    public readonly bool IsEnd => _pos >= _data.Length;

    public uint ReadTag()
    {
        uint tag = (uint)ReadVarint();
        int field = (int)(tag >> 3);
        int wire = (int)(tag & 7);
        if (field <= 0 || wire is not (0 or 1 or 2 or 5))
            throw new InvalidDataException($"Invalid protobuf tag: 0x{tag:X}");
        return tag;
    }

    public ulong ReadVarint()
    {
        ulong result = 0;
        int shift = 0;
        while (true)
        {
            if (_pos >= _data.Length)
                throw new InvalidDataException("Truncated protobuf varint.");
            byte b = _data[_pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
            shift += 7;
            if (shift >= 70)
                throw new InvalidDataException("Malformed protobuf varint.");
        }
    }

    public int ReadInt32() => unchecked((int)ReadVarint());

    public float ReadFloat()
    {
        if (_pos + 4 > _data.Length)
            throw new InvalidDataException("Truncated protobuf float.");
        float val = BinaryPrimitives.ReadSingleLittleEndian(_data.Slice(_pos, 4));
        _pos += 4;
        return val;
    }

    public ReadOnlySpan<byte> ReadBytes()
    {
        int len = (int)ReadVarint();
        if (len < 0 || _pos + len > _data.Length)
            throw new InvalidDataException("Truncated protobuf bytes.");
        var slice = _data.Slice(_pos, len);
        _pos += len;
        return slice;
    }

    public string ReadString() => Encoding.UTF8.GetString(ReadBytes());

    public void Skip(int wireType)
    {
        switch (wireType)
        {
            case ProtobufWriter.WireVarint:
                ReadVarint();
                break;
            case ProtobufWriter.WireFixed64:
                if (_pos + 8 > _data.Length) throw new InvalidDataException("Truncated fixed64.");
                _pos += 8;
                break;
            case ProtobufWriter.WireLengthDelimited:
                int len = (int)ReadVarint();
                if (len < 0 || _pos + len > _data.Length) throw new InvalidDataException("Truncated length-delimited field.");
                _pos += len;
                break;
            case ProtobufWriter.WireFixed32:
                if (_pos + 4 > _data.Length) throw new InvalidDataException("Truncated fixed32.");
                _pos += 4;
                break;
            default:
                throw new InvalidDataException($"Unsupported protobuf wire type: {wireType}");
        }
    }
}
