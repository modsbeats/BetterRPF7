using System.Buffers.Binary;
using System.Text;

namespace BetterRPF7.Core.Audio;

/// <summary>Minimal 16-bit mono WAV writer.</summary>
public static class WavFile
{
    public static byte[] FromPcm16(short[] pcm, int sampleRate)
    {
        int dataLen = pcm.Length * 2;
        var b = new byte[44 + dataLen];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(b, 0); BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), 36 + dataLen);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(b, 8); BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(20), 1); BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(24), sampleRate); BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(28), sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(32), 2); BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(34), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(b, 36); BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(40), dataLen);
        for (int i = 0; i < pcm.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(44 + i * 2), pcm[i]);
        return b;
    }
}

/// <summary>
/// Rockstar's AWC flavour of 4-bit IMA ADPCM (PC sound packs, codec 0x04): mono blocks of 0x800 bytes, each with an
/// inverted 4-byte header (s16 step index, s16 history) followed by nibbles, low nibble first (4080 samples per block).
/// Same expansion as vgmstream's decode_awc_ima (shift-and-add IMA).
/// </summary>
public static class ImaAdpcm
{
    private static readonly int[] Steps =
    {
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143,
        157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552,
        1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487,
        12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    };
    private static readonly int[] IndexAdjust = { -1, -1, -1, -1, 2, 4, 6, 8 };
    public const int BlockBytes = 0x800, BlockSamples = (BlockBytes - 4) * 2;

    private static int Expand(int code, ref int hist, ref int index)
    {
        int step = Steps[index];
        int delta = step >> 3;
        if ((code & 4) != 0) delta += step;
        if ((code & 2) != 0) delta += step >> 1;
        if ((code & 1) != 0) delta += step >> 2;
        if ((code & 8) != 0) delta = -delta;
        hist = Math.Clamp(hist + delta, -32768, 32767);
        index = Math.Clamp(index + IndexAdjust[code & 7], 0, 88);
        return hist;
    }

    public static short[] DecodeAwc(byte[] data, int totalSamples)
    {
        var pcm = new short[totalSamples];
        int outPos = 0;
        for (int blk = 0; blk * BlockBytes < data.Length && outPos < totalSamples; blk++)
        {
            int o = blk * BlockBytes;
            if (o + 4 > data.Length) break;
            int index = Math.Clamp((int)BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(o)), 0, 88);
            int hist = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(o + 2));
            int n = Math.Min(BlockSamples, totalSamples - outPos);
            for (int i = 0; i < n; i++)
            {
                int bo = o + 4 + i / 2;
                if (bo >= data.Length) { n = i; break; }
                int code = (data[bo] >> ((i & 1) != 0 ? 4 : 0)) & 0xF;
                pcm[outPos++] = (short)Expand(code, ref hist, ref index);
            }
        }
        return pcm;
    }

    /// <summary>Encoder used by the tests (and available for building PC sound packs).</summary>
    public static byte[] EncodeAwc(short[] pcm)
    {
        int blocks = (pcm.Length + BlockSamples - 1) / BlockSamples;
        var res = new byte[blocks * BlockBytes];
        int hist = 0, index = 0, pos = 0;
        for (int b = 0; b < blocks; b++)
        {
            int o = b * BlockBytes;
            BinaryPrimitives.WriteInt16LittleEndian(res.AsSpan(o), (short)index);
            BinaryPrimitives.WriteInt16LittleEndian(res.AsSpan(o + 2), (short)hist);
            for (int i = 0; i < BlockSamples; i++)
            {
                int sample = pos < pcm.Length ? pcm[pos++] : hist;
                int step = Steps[index], diff = sample - hist, code = 0;
                if (diff < 0) { code = 8; diff = -diff; }
                if (diff >= step) { code |= 4; diff -= step; }
                if (diff >= step >> 1) { code |= 2; diff -= step >> 1; }
                if (diff >= step >> 2) code |= 1;
                Expand(code, ref hist, ref index);
                int bo = o + 4 + i / 2;
                res[bo] |= (byte)(code << ((i & 1) != 0 ? 4 : 0));
            }
        }
        return res;
    }
}

/// <summary>Managed decoding of PC (and PCM) sound-pack streams to WAV, independent of CodeWalker and vgmstream.</summary>
public static class AwcPcDecoder
{
    /// <summary>16-bit mono WAV of a sound stream; supports PCM (0x00 / 0x01) and AWC IMA ADPCM (0x04).</summary>
    public static byte[] ToWav(AwcContainer awc, AwcStreamEntry s)
    {
        var fmt = awc.FormatOf(s) ?? throw new InvalidDataException("The stream has no format chunk.");
        var data = s.Audio ?? throw new InvalidDataException("The stream has no data chunk.");
        int samples = (int)fmt.Samples;
        short[] pcm;
        switch (fmt.Codec)
        {
            case 0x00: case AwcCodec.Pcm:
                samples = Math.Min(samples, data.Length / 2);
                pcm = new short[samples];
                for (int i = 0; i < samples; i++) pcm[i] = awc.BigEndian ? BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(i * 2)) : BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(i * 2));
                break;
            case AwcCodec.Ima:
                pcm = ImaAdpcm.DecodeAwc(data, samples);
                break;
            default:
                throw new NotSupportedException($"Codec 0x{fmt.Codec:X2} cannot be decoded here (PS3 = MP3 and Xbox 360 = XMA2 play through vgmstream).");
        }
        return WavFile.FromPcm16(pcm, fmt.SampleRate);
    }
}
