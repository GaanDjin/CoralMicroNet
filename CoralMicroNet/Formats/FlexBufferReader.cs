using System;
using System.Collections.Generic;
using System.Text;

namespace CoralMicroNet.Formats
{
    /// <summary>FlexBuffers value types (subset we care about, same numbering as flexbuffers.h).</summary>
    public enum FlexType
    {
        Null = 0, Int = 1, UInt = 2, Float = 3, Key = 4, String = 5,
        IndirectInt = 6, IndirectUInt = 7, IndirectFloat = 8,
        Map = 9, Vector = 10,
        VectorInt = 11, VectorUInt = 12, VectorFloat = 13, VectorKey = 14,
        VectorStringDeprecated = 15,
        Blob = 25, Bool = 26, VectorBool = 36,
    }

    /// <summary>
    /// Minimal read-only FlexBuffers reader (schema-less sibling of FlatBuffers).
    /// TFLite custom ops store their options this way; the Edge TPU op keeps its
    /// compiled DWN1 package in here.
    /// </summary>
    public readonly struct FlexRef
    {
        private readonly byte[] _buf;
        private readonly int _pos;          // where the value (or offset to it) is stored
        private readonly int _parentWidth;  // byte width of that slot
        private readonly byte _packed;      // packed type byte

        public FlexRef(byte[] buf, int pos, int parentWidth, byte packed)
        {
            _buf = buf;
            _pos = pos;
            _parentWidth = parentWidth;
            _packed = packed;
        }

        public static FlexRef Root(byte[] buf)
        {
            int rootWidth = buf[buf.Length - 1];
            byte packed = buf[buf.Length - 2];
            return new FlexRef(buf, buf.Length - 2 - rootWidth, rootWidth, packed);
        }

        public FlexType Type => (FlexType)(_packed >> 2);
        private int ChildWidth => 1 << (_packed & 3);
        private int Indirect => _pos - (int)Fb.UInt(_buf, _pos, _parentWidth);

        public long AsLong()
        {
            switch (Type)
            {
                case FlexType.Int: return Fb.Int(_buf, _pos, _parentWidth);
                case FlexType.UInt:
                case FlexType.Bool: return (long)Fb.UInt(_buf, _pos, _parentWidth);
                case FlexType.IndirectInt: return Fb.Int(_buf, Indirect, ChildWidth);
                case FlexType.IndirectUInt: return (long)Fb.UInt(_buf, Indirect, ChildWidth);
                default: throw new InvalidOperationException("Not an integer: " + Type);
            }
        }

        public double AsDouble()
        {
            switch (Type)
            {
                case FlexType.Float:
                    return _parentWidth == 4 ? BitConverter.ToSingle(_buf, _pos) : BitConverter.ToDouble(_buf, _pos);
                case FlexType.IndirectFloat:
                    return ChildWidth == 4 ? BitConverter.ToSingle(_buf, Indirect) : BitConverter.ToDouble(_buf, Indirect);
                default:
                    return AsLong();
            }
        }

        /// <summary>Raw bytes of a String or Blob, as (offset, length) into the buffer.</summary>
        public ArraySegment<byte> AsBytes()
        {
            if (Type != FlexType.String && Type != FlexType.Blob && Type != FlexType.Key)
                throw new InvalidOperationException("Not a string/blob: " + Type);
            int data = Indirect;
            if (Type == FlexType.Key)
            {
                int end = data;
                while (_buf[end] != 0) end++;
                return new ArraySegment<byte>(_buf, data, end - data);
            }
            int w = ChildWidth;
            int size = (int)Fb.UInt(_buf, data - w, w);
            return new ArraySegment<byte>(_buf, data, size);
        }

        public string AsString()
        {
            var s = AsBytes();
            return Encoding.UTF8.GetString(s.Array, s.Offset, s.Count);
        }

        /// <summary>Elements of an untyped or typed vector.</summary>
        public List<FlexRef> AsVector()
        {
            int data = Indirect;
            int w = ChildWidth;
            int len = (int)Fb.UInt(_buf, data - w, w);
            var r = new List<FlexRef>(len);
            switch (Type)
            {
                case FlexType.Vector:
                    for (int i = 0; i < len; i++)
                        r.Add(new FlexRef(_buf, data + i * w, w, _buf[data + len * w + i]));
                    break;
                case FlexType.VectorInt:
                case FlexType.VectorUInt:
                case FlexType.VectorFloat:
                case FlexType.VectorKey:
                case FlexType.VectorStringDeprecated:
                case FlexType.VectorBool:
                    FlexType et = Type == FlexType.VectorInt ? FlexType.Int
                        : Type == FlexType.VectorUInt ? FlexType.UInt
                        : Type == FlexType.VectorFloat ? FlexType.Float
                        : Type == FlexType.VectorKey ? FlexType.Key
                        : Type == FlexType.VectorBool ? FlexType.Bool
                        : FlexType.String;
                    // element child width = 1 byte for keys/strings' own data (strings carry their own size prefix width = w)
                    byte packed = (byte)(((int)et << 2) | (_packed & 3));
                    for (int i = 0; i < len; i++)
                        r.Add(new FlexRef(_buf, data + i * w, w, packed));
                    break;
                default:
                    throw new InvalidOperationException("Not a vector: " + Type);
            }
            return r;
        }

        public Dictionary<string, FlexRef> AsMap()
        {
            if (Type != FlexType.Map) throw new InvalidOperationException("Not a map: " + Type);
            int data = Indirect;
            int w = ChildWidth;
            int len = (int)Fb.UInt(_buf, data - w, w);
            int keysSlot = data - 3 * w;
            int keys = keysSlot - (int)Fb.UInt(_buf, keysSlot, w);
            int keysW = (int)Fb.UInt(_buf, data - 2 * w, w);

            var r = new Dictionary<string, FlexRef>(len);
            for (int i = 0; i < len; i++)
            {
                int kp = keys + i * keysW;
                int k = kp - (int)Fb.UInt(_buf, kp, keysW);
                int end = k;
                while (_buf[end] != 0) end++;
                string key = Encoding.UTF8.GetString(_buf, k, end - k);
                r[key] = new FlexRef(_buf, data + i * w, w, _buf[data + len * w + i]);
            }
            return r;
        }

        public override string ToString()
        {
            switch (Type)
            {
                case FlexType.Int: case FlexType.UInt: case FlexType.Bool:
                case FlexType.IndirectInt: case FlexType.IndirectUInt:
                    return AsLong().ToString();
                case FlexType.String: case FlexType.Blob:
                    return Type + "[" + AsBytes().Count + " bytes]";
                case FlexType.Key:
                    return "\"" + AsString() + "\"";
                case FlexType.Float: case FlexType.IndirectFloat:
                    return AsDouble().ToString("G6");
                default:
                    return Type.ToString();
            }
        }
    }
}
