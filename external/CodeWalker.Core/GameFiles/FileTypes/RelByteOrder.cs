using System;
using System.IO;

namespace CodeWalker.GameFiles
{
    /// <summary>Reads numbers big endian (Xbox 360 / PS3 audio .rel files). BinaryReader's numeric reads are virtual, so every reader in RelFile just works.</summary>
    public class BigEndianBinaryReader : BinaryReader
    {
        public BigEndianBinaryReader(Stream input) : base(input) { }

        private byte[] Take(int n)
        {
            var b = ReadBytes(n);
            if (b.Length != n) throw new EndOfStreamException();
            Array.Reverse(b);
            return b;
        }
        public override short ReadInt16() { return BitConverter.ToInt16(Take(2), 0); }
        public override ushort ReadUInt16() { return BitConverter.ToUInt16(Take(2), 0); }
        public override int ReadInt32() { return BitConverter.ToInt32(Take(4), 0); }
        public override uint ReadUInt32() { return BitConverter.ToUInt32(Take(4), 0); }
        public override long ReadInt64() { return BitConverter.ToInt64(Take(8), 0); }
        public override ulong ReadUInt64() { return BitConverter.ToUInt64(Take(8), 0); }
        public override float ReadSingle() { return BitConverter.ToSingle(Take(4), 0); }
        public override double ReadDouble() { return BitConverter.ToDouble(Take(8), 0); }
    }

    /// <summary>Writes numbers big endian (see <see cref="BigEndianBinaryReader"/>).</summary>
    public class BigEndianBinaryWriter : BinaryWriter
    {
        public BigEndianBinaryWriter(Stream output) : base(output) { }

        private void Put(byte[] b) { Array.Reverse(b); base.Write(b, 0, b.Length); }
        public override void Write(short value) { Put(BitConverter.GetBytes(value)); }
        public override void Write(ushort value) { Put(BitConverter.GetBytes(value)); }
        public override void Write(int value) { Put(BitConverter.GetBytes(value)); }
        public override void Write(uint value) { Put(BitConverter.GetBytes(value)); }
        public override void Write(long value) { Put(BitConverter.GetBytes(value)); }
        public override void Write(ulong value) { Put(BitConverter.GetBytes(value)); }
        public override void Write(float value) { Put(BitConverter.GetBytes(value)); }
        public override void Write(double value) { Put(BitConverter.GetBytes(value)); }
    }
}
