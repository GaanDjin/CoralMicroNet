using System;
using System.Collections.Generic;
using System.IO;

namespace CoralMicroNet.Formats
{
    /// <summary>TFLite tensor element types (schema.fbs TensorType).</summary>
    public enum TfLiteTensorType : byte
    {
        Float32 = 0, Float16 = 1, Int32 = 2, UInt8 = 3, Int64 = 4, String = 5, Bool = 6,
        Int16 = 7, Complex64 = 8, Int8 = 9, Float64 = 10, Complex128 = 11, UInt64 = 12,
        Resource = 13, Variant = 14, UInt32 = 15, UInt16 = 16, Int4 = 17,
    }

    public sealed class TfLiteTensorInfo
    {
        public int Index;
        public string Name;
        public int[] Shape;
        public TfLiteTensorType Type;
        public uint Buffer;
        public float[] Scale;
        public long[] ZeroPoint;

        public override string ToString()
        {
            string q = Scale != null && Scale.Length > 0
                ? $" q(scale={Scale[0]:G6}, zp={(ZeroPoint != null && ZeroPoint.Length > 0 ? ZeroPoint[0] : 0)}{(Scale.Length > 1 ? $", +{Scale.Length - 1} more" : "")})"
                : "";
            return $"#{Index} {Type} [{string.Join(",", Shape)}] \"{Name}\"{q}";
        }
    }

    public sealed class TfLiteOperatorInfo
    {
        public int Index;
        public int OpcodeIndex;
        public string OpName;          // builtin name or custom code
        public bool IsCustom;
        public int[] Inputs;
        public int[] Outputs;
        public byte[] CustomOptions;   // raw custom_options bytes (may be empty)
    }

    public sealed class TfLiteSubgraphInfo
    {
        public string Name;
        public List<TfLiteTensorInfo> Tensors = new List<TfLiteTensorInfo>();
        public int[] Inputs;
        public int[] Outputs;
        public List<TfLiteOperatorInfo> Operators = new List<TfLiteOperatorInfo>();
    }

    /// <summary>
    /// Pure C# reader for a .tflite flatbuffer (identifier "TFL3"). Field ids follow
    /// tensorflow/lite/schema/schema.fbs.
    /// </summary>
    public sealed class TfLiteFile
    {
        public byte[] Data;
        public uint Version;
        public string Description;
        public List<TfLiteSubgraphInfo> Subgraphs = new List<TfLiteSubgraphInfo>();

        // Model fields
        private const int Model_Version = 0, Model_OperatorCodes = 1, Model_Subgraphs = 2,
                          Model_Description = 3, Model_Buffers = 4;
        // OperatorCode fields
        private const int OpCode_DeprecatedBuiltin = 0, OpCode_CustomCode = 1, OpCode_Builtin = 3;
        // SubGraph fields
        private const int Sg_Tensors = 0, Sg_Inputs = 1, Sg_Outputs = 2, Sg_Operators = 3, Sg_Name = 4;
        // Tensor fields
        private const int T_Shape = 0, T_Type = 1, T_Buffer = 2, T_Name = 3, T_Quant = 4;
        // QuantizationParameters fields
        private const int Q_Scale = 2, Q_ZeroPoint = 3;
        // Operator fields
        private const int Op_OpcodeIndex = 0, Op_Inputs = 1, Op_Outputs = 2, Op_CustomOptions = 5,
                          Op_LargeCustomOptionsOffset = 9, Op_LargeCustomOptionsSize = 10;
        // Buffer fields
        private const int B_Data = 0, B_Offset = 1, B_Size = 2;

        private FbVector? _buffers;

        public static TfLiteFile Load(string path) => Parse(File.ReadAllBytes(path));

        public static TfLiteFile Parse(byte[] data)
        {
            string ident = FbTable.Identifier(data);
            if (ident != "TFL3")
                throw new InvalidDataException($"Not a TFLite model (identifier '{ident}', expected 'TFL3').");

            var f = new TfLiteFile { Data = data };
            var model = FbTable.Root(data);
            f.Version = model.GetUInt(Model_Version);
            f.Description = model.GetString(Model_Description);
            f._buffers = model.GetVector(Model_Buffers);

            // Operator codes -> names
            var codes = new List<(string name, bool custom)>();
            var oc = model.GetVector(Model_OperatorCodes);
            if (oc.HasValue)
            {
                for (int i = 0; i < oc.Value.Length; i++)
                {
                    var c = oc.Value.Table(i);
                    // builtin_code (int) supersedes deprecated_builtin_code (byte) when > 127 is needed.
                    int builtin = Math.Max(c.GetSByte(OpCode_DeprecatedBuiltin), c.GetInt(OpCode_Builtin));
                    string custom = c.GetString(OpCode_CustomCode);
                    bool isCustom = builtin == BuiltinCustom;
                    codes.Add((isCustom ? custom : BuiltinName(builtin), isCustom));
                }
            }

            var sgs = model.GetVector(Model_Subgraphs);
            if (sgs.HasValue)
            {
                for (int s = 0; s < sgs.Value.Length; s++)
                {
                    var sg = sgs.Value.Table(s);
                    var info = new TfLiteSubgraphInfo
                    {
                        Name = sg.GetString(Sg_Name),
                        Inputs = sg.GetVector(Sg_Inputs)?.ToIntArray() ?? new int[0],
                        Outputs = sg.GetVector(Sg_Outputs)?.ToIntArray() ?? new int[0],
                    };

                    var tensors = sg.GetVector(Sg_Tensors);
                    for (int t = 0; tensors.HasValue && t < tensors.Value.Length; t++)
                    {
                        var tt = tensors.Value.Table(t);
                        var ti = new TfLiteTensorInfo
                        {
                            Index = t,
                            Name = tt.GetString(T_Name),
                            Shape = tt.GetVector(T_Shape)?.ToIntArray() ?? new int[0],
                            Type = (TfLiteTensorType)tt.GetByte(T_Type),
                            Buffer = tt.GetUInt(T_Buffer),
                        };
                        var q = tt.GetTable(T_Quant);
                        if (q.HasValue)
                        {
                            ti.Scale = q.Value.GetVector(Q_Scale)?.ToFloatArray();
                            ti.ZeroPoint = q.Value.GetVector(Q_ZeroPoint)?.ToLongArray();
                        }
                        info.Tensors.Add(ti);
                    }

                    var ops = sg.GetVector(Sg_Operators);
                    for (int o = 0; ops.HasValue && o < ops.Value.Length; o++)
                    {
                        var op = ops.Value.Table(o);
                        int idx = (int)op.GetUInt(Op_OpcodeIndex);
                        var oi = new TfLiteOperatorInfo
                        {
                            Index = o,
                            OpcodeIndex = idx,
                            OpName = idx < codes.Count ? codes[idx].name : "?",
                            IsCustom = idx < codes.Count && codes[idx].custom,
                            Inputs = op.GetVector(Op_Inputs)?.ToIntArray() ?? new int[0],
                            Outputs = op.GetVector(Op_Outputs)?.ToIntArray() ?? new int[0],
                            CustomOptions = op.GetBytes(Op_CustomOptions),
                        };
                        // Models > 2GB keep custom options outside the flatbuffer.
                        ulong lOff = op.GetULong(Op_LargeCustomOptionsOffset);
                        ulong lSize = op.GetULong(Op_LargeCustomOptionsSize);
                        if (oi.CustomOptions.Length == 0 && lSize > 0)
                        {
                            oi.CustomOptions = new byte[lSize];
                            Buffer.BlockCopy(data, (int)lOff, oi.CustomOptions, 0, (int)lSize);
                        }
                        info.Operators.Add(oi);
                    }

                    f.Subgraphs.Add(info);
                }
            }
            return f;
        }

        /// <summary>Raw constant data for a tensor's buffer index (weights etc.), or empty.</summary>
        public ArraySegment<byte> GetBufferData(uint bufferIndex)
        {
            if (!_buffers.HasValue || bufferIndex >= _buffers.Value.Length) return new ArraySegment<byte>(Data, 0, 0);
            var b = _buffers.Value.Table((int)bufferIndex);
            var v = b.GetVector(B_Data);
            if (v.HasValue) return new ArraySegment<byte>(Data, v.Value.Start, v.Value.Length);
            ulong off = b.GetULong(B_Offset), size = b.GetULong(B_Size);
            if (size > 0) return new ArraySegment<byte>(Data, (int)off, (int)size);
            return new ArraySegment<byte>(Data, 0, 0);
        }

        public const int BuiltinCustom = 32;

        // Only the ops likely to appear around an Edge TPU graph; others print as BUILTIN_<n>.
        private static readonly Dictionary<int, string> BuiltinNames = new Dictionary<int, string>
        {
            { 0, "ADD" }, { 1, "AVERAGE_POOL_2D" }, { 2, "CONCATENATION" }, { 3, "CONV_2D" },
            { 4, "DEPTHWISE_CONV_2D" }, { 5, "DEPTH_TO_SPACE" }, { 6, "DEQUANTIZE" },
            { 9, "FULLY_CONNECTED" }, { 14, "LOGISTIC" }, { 17, "MAX_POOL_2D" }, { 18, "MUL" },
            { 19, "RELU" }, { 21, "RELU6" }, { 22, "RESHAPE" }, { 23, "RESIZE_BILINEAR" },
            { 25, "SOFTMAX" }, { 28, "TANH" }, { 32, "CUSTOM" }, { 34, "PAD" }, { 39, "TRANSPOSE" },
            { 16, "LSTM" }, { 40, "MEAN" }, { 41, "SUB" }, { 44, "UNIDIRECTIONAL_SEQUENCE_LSTM" }, { 45, "SQUEEZE" }, { 49, "SPLIT" }, { 56, "ARG_MAX" },
            { 74, "SUM" }, { 83, "PACK" }, { 97, "RESIZE_NEAREST_NEIGHBOR" }, { 114, "QUANTIZE" },
        };

        public static string BuiltinName(int code) =>
            BuiltinNames.TryGetValue(code, out var n) ? n : "BUILTIN_" + code;
    }
}
