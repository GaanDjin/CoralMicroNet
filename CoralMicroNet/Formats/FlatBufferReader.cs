using System;
using System.Text;

namespace CoralMicroNet.Formats
{
    /// <summary>
    /// Minimal, dependency-free, read-only FlatBuffers accessor.
    /// Fields are addressed by their schema id (declaration order, starting at 0;
    /// a union field takes two ids: the hidden _type field, then the value).
    /// All reads are little-endian and unaligned-safe.
    /// </summary>
    public readonly struct FbTable
    {
        public readonly byte[] Buf;
        public readonly int Pos;

        public FbTable(byte[] buf, int pos)
        {
            Buf = buf;
            Pos = pos;
        }

        /// <summary>Root table of a flatbuffer that starts at <paramref name="start"/>.</summary>
        public static FbTable Root(byte[] buf, int start = 0)
        {
            return new FbTable(buf, start + (int)Fb.U32(buf, start));
        }

        /// <summary>The 4-char file identifier (bytes 4..7), or null if the buffer is too short.</summary>
        public static string Identifier(byte[] buf, int start = 0)
        {
            if (buf.Length < start + 8) return null;
            return Encoding.ASCII.GetString(buf, start + 4, 4);
        }

        private int VTable => Pos - Fb.I32(Buf, Pos);

        /// <summary>Offset of the field from the table start, or 0 if absent.</summary>
        public int FieldOffset(int id)
        {
            int vt = VTable;
            int vtLen = Fb.U16(Buf, vt);
            int slot = 4 + id * 2;
            if (slot + 2 > vtLen) return 0;
            return Fb.U16(Buf, vt + slot);
        }

        public bool Has(int id) => FieldOffset(id) != 0;

        public byte GetByte(int id, byte def = 0) { int o = FieldOffset(id); return o == 0 ? def : Buf[Pos + o]; }
        public sbyte GetSByte(int id, sbyte def = 0) { int o = FieldOffset(id); return o == 0 ? def : (sbyte)Buf[Pos + o]; }
        public bool GetBool(int id, bool def = false) { int o = FieldOffset(id); return o == 0 ? def : Buf[Pos + o] != 0; }
        public short GetShort(int id, short def = 0) { int o = FieldOffset(id); return o == 0 ? def : (short)Fb.U16(Buf, Pos + o); }
        public int GetInt(int id, int def = 0) { int o = FieldOffset(id); return o == 0 ? def : Fb.I32(Buf, Pos + o); }
        public uint GetUInt(int id, uint def = 0) { int o = FieldOffset(id); return o == 0 ? def : Fb.U32(Buf, Pos + o); }
        public long GetLong(int id, long def = 0) { int o = FieldOffset(id); return o == 0 ? def : BitConverter.ToInt64(Buf, Pos + o); }
        public ulong GetULong(int id, ulong def = 0) { int o = FieldOffset(id); return o == 0 ? def : BitConverter.ToUInt64(Buf, Pos + o); }
        public float GetFloat(int id, float def = 0) { int o = FieldOffset(id); return o == 0 ? def : BitConverter.ToSingle(Buf, Pos + o); }

        /// <summary>Position of an inline struct field (structs are stored in-place), or -1.</summary>
        public int GetStructPos(int id) { int o = FieldOffset(id); return o == 0 ? -1 : Pos + o; }

        public FbTable? GetTable(int id)
        {
            int o = FieldOffset(id);
            if (o == 0) return null;
            int p = Pos + o;
            return new FbTable(Buf, p + Fb.I32(Buf, p));
        }

        public string GetString(int id)
        {
            var v = GetVector(id);
            return v.HasValue ? Encoding.UTF8.GetString(Buf, v.Value.Start, v.Value.Length) : null;
        }

        /// <summary>A vector field. For a string field this gives the raw bytes (no terminator).</summary>
        public FbVector? GetVector(int id)
        {
            int o = FieldOffset(id);
            if (o == 0) return null;
            int p = Pos + o;
            int vec = p + Fb.I32(Buf, p);
            return new FbVector(Buf, vec + 4, (int)Fb.U32(Buf, vec));
        }

        /// <summary>A [ubyte] or string field as a copied byte array (empty if absent).</summary>
        public byte[] GetBytes(int id)
        {
            var v = GetVector(id);
            return v.HasValue ? v.Value.ToBytes() : new byte[0];
        }
    }

    public readonly struct FbVector
    {
        public readonly byte[] Buf;
        /// <summary>Position of element 0.</summary>
        public readonly int Start;
        public readonly int Length;

        public FbVector(byte[] buf, int start, int length)
        {
            Buf = buf;
            Start = start;
            Length = length;
        }

        public byte Byte(int i) => Buf[Start + i];
        public int Int(int i) => Fb.I32(Buf, Start + i * 4);
        public long Long(int i) => BitConverter.ToInt64(Buf, Start + i * 8);
        public float Float(int i) => BitConverter.ToSingle(Buf, Start + i * 4);

        public FbTable Table(int i)
        {
            int p = Start + i * 4;
            return new FbTable(Buf, p + Fb.I32(Buf, p));
        }

        /// <summary>Element i of a [string] vector, as raw bytes (strings may hold binary).</summary>
        public FbVector StringBytes(int i)
        {
            int p = Start + i * 4;
            int s = p + Fb.I32(Buf, p);
            return new FbVector(Buf, s + 4, (int)Fb.U32(Buf, s));
        }

        public string String(int i)
        {
            var s = StringBytes(i);
            return Encoding.UTF8.GetString(Buf, s.Start, s.Length);
        }

        public int[] ToIntArray()
        {
            var r = new int[Length];
            for (int i = 0; i < Length; i++) r[i] = Int(i);
            return r;
        }

        public long[] ToLongArray()
        {
            var r = new long[Length];
            for (int i = 0; i < Length; i++) r[i] = Long(i);
            return r;
        }

        public float[] ToFloatArray()
        {
            var r = new float[Length];
            for (int i = 0; i < Length; i++) r[i] = Float(i);
            return r;
        }

        public byte[] ToBytes()
        {
            var r = new byte[Length];
            Buffer.BlockCopy(Buf, Start, r, 0, Length);
            return r;
        }
    }

    internal static class Fb
    {
        public static int U16(byte[] b, int p) => b[p] | (b[p + 1] << 8);
        public static int I32(byte[] b, int p) => b[p] | (b[p + 1] << 8) | (b[p + 2] << 16) | (b[p + 3] << 24);
        public static uint U32(byte[] b, int p) => (uint)I32(b, p);

        /// <summary>Unsigned little-endian integer of 1, 2, 4 or 8 bytes.</summary>
        public static ulong UInt(byte[] b, int p, int width)
        {
            switch (width)
            {
                case 1: return b[p];
                case 2: return (ulong)U16(b, p);
                case 4: return U32(b, p);
                default: return BitConverter.ToUInt64(b, p);
            }
        }

        /// <summary>Signed little-endian integer of 1, 2, 4 or 8 bytes.</summary>
        public static long Int(byte[] b, int p, int width)
        {
            switch (width)
            {
                case 1: return (sbyte)b[p];
                case 2: return (short)U16(b, p);
                case 4: return I32(b, p);
                default: return BitConverter.ToInt64(b, p);
            }
        }
    }
}
