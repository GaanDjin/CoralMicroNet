using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace CoralMicroNet.Formats
{
    // Enums from libedgetpu executable/executable.fbs (namespace platforms.darwinn).

    public enum ExecutableType : short { StandAlone = 0, ParameterCaching = 1, ExecutionOnly = 2 }

    /// <summary>Which base address a patch point in the instruction bitstream receives.</summary>
    public enum FieldDescription : short
    {
        BaseAddressOutputActivation = 0,
        BaseAddressInputActivation = 1,
        BaseAddressParameter = 2,
        BaseAddressScratch = 3,
    }

    public enum FieldPosition : short { Lower32Bit = 0, Upper32Bit = 1 }

    public enum DarwinnDataType : short
    {
        FixedPoint8 = 0, FixedPoint16 = 1, SignedFixedPoint32 = 2, BFloat = 3, Half = 4,
        Single = 5, SignedFixedPoint8 = 8, SignedFixedPoint16 = 9,
    }

    public enum DmaDirection : short { Infeed = 0, Outfeed = 1 }

    public enum DmaHintKind : byte { None = 0, Descriptor = 1, Instruction = 2, Interrupt = 3, Fence = 4 }

    public sealed class FieldMeta
    {
        public FieldDescription Desc;
        public int Batch;
        public string Name;
        public FieldPosition Position;

        public override string ToString() => $"{Desc}{(Name != null ? $"(\"{Name}\")" : "")} b{Batch} {Position}";
    }

    /// <summary>A spot in an instruction bitstream where a 32-bit address half must be written.</summary>
    public sealed class FieldOffset
    {
        public FieldMeta Meta;
        public int OffsetBit;
    }

    public sealed class InstructionBitstream
    {
        public byte[] Bitstream;
        public List<FieldOffset> FieldOffsets = new List<FieldOffset>();
    }

    public sealed class DmaHint
    {
        public DmaHintKind Kind;
        public DmaDirection Direction;
        // Descriptor
        public FieldMeta Meta;
        public int OffsetInBytes;
        public int SizeInBytes;
        // Instruction
        public int InstructionChunkIndex;
        // Interrupt
        public short InterruptType;

        public override string ToString()
        {
            switch (Kind)
            {
                case DmaHintKind.Descriptor:
                    return $"{Direction,-7} DMA     {Meta.Desc,-28} name={Meta.Name ?? "-"} off={OffsetInBytes} size={SizeInBytes}";
                case DmaHintKind.Instruction:
                    return $"{Direction,-7} INSTR   chunk {InstructionChunkIndex}";
                case DmaHintKind.Interrupt:
                    return $"{Direction,-7} IRQ     scalar_core_int_{InterruptType}";
                case DmaHintKind.Fence:
                    return $"{Direction,-7} FENCE";
                default:
                    return $"{Direction,-7} ?";
            }
        }
    }

    public sealed class OutputLayout
    {
        public int[] YCoordinateToLinearTileId;
        public int[] XCoordinateToLinearTileId;
        public int[] LinearizedTileByteOffset;
        public int[] XCoordinateToLocalByteOffset;
        public int[] YCoordinateToLocalYOffset;
        public int[] XCoordinateToLocalYRowSize;
    }

    public sealed class DarwinnLayer
    {
        public bool IsOutput;
        public string Name;
        public int SizeBytes;
        public int Y, X, Z;
        public int ZeroPoint;
        public float DequantizationFactor;
        public DarwinnDataType DataType;
        public int ExecutionCountPerInference;
        public bool CacheOnDram;
        public (int start, int end)[] Shape;
        public OutputLayout Layout;   // output layers only

        public int BytesPerElement =>
            DataType == DarwinnDataType.FixedPoint16 || DataType == DarwinnDataType.SignedFixedPoint16 || DataType == DarwinnDataType.Half || DataType == DarwinnDataType.BFloat ? 2
            : DataType == DarwinnDataType.SignedFixedPoint32 || DataType == DarwinnDataType.Single ? 4 : 1;

        /// <summary>
        /// Converts a raw device-layout output buffer into plain [y][x][z] order.
        /// The TPU writes each output split across tiles; OutputLayout says where each (y, x)
        /// column of z values landed: tile = ytile[y] + xtile[x], then
        /// byte = tile_offset[tile] + ylocal[y] * row_size[x] + xlocal[x].
        /// </summary>
        public byte[] ToLinear(byte[] raw)
        {
            int zBytes = Z * BytesPerElement;
            var lin = new byte[Y * X * zBytes];
            var L = Layout;
            if (L?.LinearizedTileByteOffset == null || L.LinearizedTileByteOffset.Length == 0)
            {
                Buffer.BlockCopy(raw, 0, lin, 0, Math.Min(raw.Length, lin.Length));
                return lin;
            }
            for (int y = 0; y < Y; y++)
            {
                for (int x = 0; x < X; x++)
                {
                    int tile = L.YCoordinateToLinearTileId[y] + L.XCoordinateToLinearTileId[x];
                    int src = L.LinearizedTileByteOffset[tile]
                            + L.YCoordinateToLocalYOffset[y] * L.XCoordinateToLocalYRowSize[x]
                            + L.XCoordinateToLocalByteOffset[x];
                    if (src < 0 || src + zBytes > raw.Length)
                        throw new InvalidDataException($"Output '{Name}' layout points outside buffer at y={y} x={x} (src {src})");
                    Buffer.BlockCopy(raw, src, lin, (y * X + x) * zBytes, zBytes);
                }
            }
            return lin;
        }

        public override string ToString()
        {
            string shape = Shape != null && Shape.Length > 0
                ? " shape=[" + string.Join(",", Array.ConvertAll(Shape, r => $"{r.start}..{r.end}")) + "]"
                : "";
            return $"\"{Name}\" {DataType} y={Y} x={X} z={Z} bytes={SizeBytes} zp={ZeroPoint} scale={DequantizationFactor:G6}{shape}";
        }
    }

    public sealed class DarwinnExecutable
    {
        public int Version;
        public string Name;
        public string Chip;
        public ExecutableType Type;
        public int BatchSize;
        public int ScratchSizeBytes;
        public ulong ParameterCachingToken;
        public bool UseTpuDramForParameters;
        public int UsedNarrowMemoryBytesPerTile;
        public long EstimatedCycles;
        public byte[] SerializedModel;
        public byte[] Parameters;
        public List<InstructionBitstream> Bitstreams = new List<InstructionBitstream>();
        public List<DmaHint> DmaHints = new List<DmaHint>();
        public bool DmaFullyDeterministic;
        public List<DarwinnLayer> InputLayers = new List<DarwinnLayer>();
        public List<DarwinnLayer> OutputLayers = new List<DarwinnLayer>();

        public static DarwinnExecutable Parse(byte[] buf, int start)
        {
            var t = FbTable.Root(buf, start);
            var e = new DarwinnExecutable
            {
                Version = t.GetInt(0),
                Name = t.GetString(1),
                SerializedModel = t.GetBytes(2),
                BatchSize = t.GetInt(3),
                ScratchSizeBytes = t.GetInt(4),
                Parameters = t.GetBytes(6),
                Chip = t.GetString(10),
                UsedNarrowMemoryBytesPerTile = t.GetInt(12),
                Type = (ExecutableType)t.GetShort(13),
                ParameterCachingToken = t.GetULong(14),
                UseTpuDramForParameters = t.GetBool(15),
                EstimatedCycles = t.Has(16) ? t.GetLong(16) : t.GetInt(11),
            };

            var bs = t.GetVector(5);
            for (int i = 0; bs.HasValue && i < bs.Value.Length; i++)
            {
                var b = bs.Value.Table(i);
                var ib = new InstructionBitstream { Bitstream = b.GetBytes(0) };
                var fos = b.GetVector(1);
                for (int j = 0; fos.HasValue && j < fos.Value.Length; j++)
                {
                    var fo = fos.Value.Table(j);
                    ib.FieldOffsets.Add(new FieldOffset { Meta = ReadMeta(fo.GetTable(0)), OffsetBit = fo.GetInt(1) });
                }
                e.Bitstreams.Add(ib);
            }

            var hints = t.GetTable(7);
            if (hints.HasValue)
            {
                e.DmaFullyDeterministic = hints.Value.GetBool(1);
                var hv = hints.Value.GetVector(0);
                for (int i = 0; hv.HasValue && i < hv.Value.Length; i++)
                {
                    var h = hv.Value.Table(i);
                    var d = new DmaHint
                    {
                        Kind = (DmaHintKind)h.GetByte(0),
                        Direction = (DmaDirection)h.GetShort(2),
                    };
                    var u = h.GetTable(1);
                    if (u.HasValue)
                    {
                        switch (d.Kind)
                        {
                            case DmaHintKind.Descriptor:
                                d.Meta = ReadMeta(u.Value.GetTable(0));
                                d.OffsetInBytes = u.Value.GetInt(1);
                                d.SizeInBytes = u.Value.GetInt(2);
                                break;
                            case DmaHintKind.Instruction:
                                d.InstructionChunkIndex = u.Value.GetInt(0);
                                break;
                            case DmaHintKind.Interrupt:
                                d.InterruptType = u.Value.GetShort(0);
                                break;
                        }
                    }
                    e.DmaHints.Add(d);
                }
            }

            ReadLayers(t.GetVector(8), e.InputLayers);
            ReadLayers(t.GetVector(9), e.OutputLayers);
            return e;
        }

        private static FieldMeta ReadMeta(FbTable? m)
        {
            if (!m.HasValue) return new FieldMeta();
            return new FieldMeta
            {
                Desc = (FieldDescription)m.Value.GetShort(0),
                Batch = m.Value.GetInt(1),
                Name = m.Value.GetString(2),
                Position = (FieldPosition)m.Value.GetShort(3),
            };
        }

        private static void ReadLayers(FbVector? v, List<DarwinnLayer> into)
        {
            for (int i = 0; v.HasValue && i < v.Value.Length; i++)
            {
                var l = v.Value.Table(i);
                var layer = new DarwinnLayer
                {
                    Name = l.GetString(0),
                    SizeBytes = l.GetInt(1),
                    Y = l.GetInt(2),
                    X = l.GetInt(3),
                    Z = l.GetInt(4),
                    DataType = (DarwinnDataType)l.GetShort(6),
                    IsOutput = l.GetByte(7) == 1,
                    ExecutionCountPerInference = l.GetInt(9, 1),
                    CacheOnDram = l.GetBool(10),
                };
                var num = l.GetTable(5);
                if (num.HasValue)
                {
                    layer.ZeroPoint = num.Value.GetInt(0);
                    layer.DequantizationFactor = num.Value.GetFloat(1);
                }
                var shape = l.GetTable(11);
                if (shape.HasValue)
                {
                    var dims = shape.Value.GetVector(0); // [Range] structs, 8 bytes each
                    if (dims.HasValue)
                    {
                        layer.Shape = new (int, int)[dims.Value.Length];
                        for (int d = 0; d < dims.Value.Length; d++)
                            layer.Shape[d] = (dims.Value.Int(d * 2), dims.Value.Int(d * 2 + 1));
                    }
                }
                if (layer.IsOutput)
                {
                    var ol = l.GetTable(8);
                    var lay = ol?.GetTable(0);
                    if (lay.HasValue)
                    {
                        layer.Layout = new OutputLayout
                        {
                            YCoordinateToLinearTileId = lay.Value.GetVector(0)?.ToIntArray(),
                            XCoordinateToLinearTileId = lay.Value.GetVector(1)?.ToIntArray(),
                            LinearizedTileByteOffset = lay.Value.GetVector(2)?.ToIntArray(),
                            XCoordinateToLocalByteOffset = lay.Value.GetVector(3)?.ToIntArray(),
                            YCoordinateToLocalYOffset = lay.Value.GetVector(4)?.ToIntArray(),
                            XCoordinateToLocalYRowSize = lay.Value.GetVector(5)?.ToIntArray(),
                        };
                    }
                }
                into.Add(layer);
            }
        }
    }

    /// <summary>A DWN1 package: the compiled Edge TPU program inside "edgetpu-custom-op".</summary>
    public sealed class DarwinnPackage
    {
        public int MinRuntimeVersion;
        public string CompilerVersion;
        public int VirtualChipId;
        public string ModelIdentifier;
        public int SignatureBytes;
        public List<DarwinnExecutable> Executables = new List<DarwinnExecutable>();

        public static DarwinnPackage Parse(byte[] buf, int start = 0)
        {
            string ident = FbTable.Identifier(buf, start);
            if (ident != "DWN1")
                throw new InvalidDataException($"Not a DarwiNN package (identifier '{ident}', expected 'DWN1').");

            var t = FbTable.Root(buf, start);
            var p = new DarwinnPackage
            {
                MinRuntimeVersion = t.GetInt(0),
                SignatureBytes = t.GetVector(2)?.Length ?? 0,
                CompilerVersion = t.GetString(4),
                VirtualChipId = t.GetInt(5),
                ModelIdentifier = t.GetString(7),
            };

            // serialized_multi_executable is itself a MultiExecutable flatbuffer whose
            // [string] entries are each a serialized Executable flatbuffer.
            var multi = t.GetVector(1);
            if (multi.HasValue)
            {
                var me = FbTable.Root(buf, multi.Value.Start);
                var exes = me.GetVector(0);
                for (int i = 0; exes.HasValue && i < exes.Value.Length; i++)
                {
                    var s = exes.Value.StringBytes(i);
                    p.Executables.Add(DarwinnExecutable.Parse(buf, s.Start));
                }
            }
            return p;
        }

        /// <summary>
        /// Pulls the DWN1 package out of an edgetpu-custom-op's custom_options.
        /// Those are a FlexBuffer map; key "4" holds the main serialized package and
        /// key "7" any extra ones (multi-chip). Falls back to a byte scan.
        /// </summary>
        public static List<(string key, byte[] bytes)> ExtractFromCustomOptions(byte[] customOptions, out Dictionary<string, string> mapSummary)
        {
            var result = new List<(string, byte[])>();
            mapSummary = new Dictionary<string, string>();
            try
            {
                var map = FlexRef.Root(customOptions).AsMap();
                foreach (var kv in map) mapSummary[kv.Key] = kv.Value.ToString();

                if (map.TryGetValue("4", out var main))
                    result.Add(("4", Copy(main.AsBytes())));
                if (map.TryGetValue("7", out var rest))
                {
                    int i = 0;
                    foreach (var r in rest.AsVector())
                        result.Add(($"7[{i++}]", Copy(r.AsBytes())));
                }
            }
            catch (Exception ex)
            {
                mapSummary["<flexbuffer error>"] = ex.Message;
            }

            if (result.Count == 0)
            {
                // Fallback: find "DWN1" and back up 4 bytes to the root offset.
                byte[] tag = Encoding.ASCII.GetBytes("DWN1");
                for (int i = 4; i + 4 <= customOptions.Length; i++)
                {
                    if (customOptions[i] == tag[0] && customOptions[i + 1] == tag[1] &&
                        customOptions[i + 2] == tag[2] && customOptions[i + 3] == tag[3])
                    {
                        var b = new byte[customOptions.Length - (i - 4)];
                        Buffer.BlockCopy(customOptions, i - 4, b, 0, b.Length);
                        result.Add(("scan@" + (i - 4), b));
                        break;
                    }
                }
            }
            return result;
        }

        private static byte[] Copy(ArraySegment<byte> s)
        {
            var b = new byte[s.Count];
            Buffer.BlockCopy(s.Array, s.Offset, b, 0, s.Count);
            return b;
        }
    }
}
