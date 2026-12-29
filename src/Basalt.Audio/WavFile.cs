// src/Basalt.Audio/WavFile.cs
using System.Buffers.Binary;

namespace Basalt.Audio;

public static class WavFile
{
    public static (short[] Pcm, int SampleRate, int Channels) Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 12 ||
            !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
            !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException($"'{path}' is not a RIFF/WAVE file");

        int pos = 12, format = 0, channels = 0, rate = 0, bits = 0;
        ReadOnlySpan<byte> data = default;

        while (pos + 8 <= bytes.Length)
        {
            var id = bytes.AsSpan(pos, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
            int avail = Math.Min(size, bytes.Length - pos - 8);
            var body = bytes.AsSpan(pos + 8, avail);

            if (id.SequenceEqual("fmt "u8) && body.Length >= 16)
            {
                format = BinaryPrimitives.ReadUInt16LittleEndian(body);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
                bits = BinaryPrimitives.ReadUInt16LittleEndian(body[14..]);
            }
            else if (id.SequenceEqual("data"u8))
            {
                data = body;
            }

            pos += 8 + size + (size & 1);
        }

        if (channels <= 0 || rate <= 0 || data.IsEmpty)
            throw new InvalidDataException($"'{path}': missing fmt/data chunk");

        int bytesPerSample = bits / 8;
        if (bytesPerSample <= 0) throw new InvalidDataException($"'{path}': bad bit depth {bits}");
        int count = data.Length / bytesPerSample;
        var pcm = new short[count];

        switch (bits)
        {
            case 8:
                for (int i = 0; i < count; i++) pcm[i] = (short)((data[i] - 128) << 8);
                break;
            case 16:
                for (int i = 0; i < count; i++)
                    pcm[i] = BinaryPrimitives.ReadInt16LittleEndian(data[(i * 2)..]);
                break;
            case 24:
                for (int i = 0; i < count; i++)
                {
                    int o = i * 3;
                    int v = data[o] | (data[o + 1] << 8) | ((sbyte)data[o + 2] << 16);
                    pcm[i] = (short)(v >> 8);
                }
                break;
            case 32 when format == 3:
                for (int i = 0; i < count; i++)
                {
                    float f = BitConverter.Int32BitsToSingle(
                        BinaryPrimitives.ReadInt32LittleEndian(data[(i * 4)..]));
                    pcm[i] = (short)(Math.Clamp(f, -1f, 1f) * short.MaxValue);
                }
                break;
            case 32:
                for (int i = 0; i < count; i++)
                    pcm[i] = (short)(BinaryPrimitives.ReadInt32LittleEndian(data[(i * 4)..]) >> 16);
                break;
            default:
                throw new NotSupportedException($"'{path}': {bits}-bit format {format} not supported");
        }

        return (pcm, rate, channels);
    }

    public static void Save(string path, ReadOnlySpan<short> pcm, int sampleRate, int channels)
    {
        int dataBytes = pcm.Length * 2;
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        w.Write("RIFF"u8);
        w.Write(36 + dataBytes);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((ushort)1);                       // PCM
        w.Write((ushort)channels);
        w.Write(sampleRate);
        w.Write(sampleRate * channels * 2);       // byte rate
        w.Write((ushort)(channels * 2));          // block align
        w.Write((ushort)16);
        w.Write("data"u8);
        w.Write(dataBytes);
        foreach (var s in pcm) w.Write(s);
    }
}