using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CoralMicroNet.Cpu;
using CoralMicroNet.Formats;
using CoralMicroNet.Usb;

namespace CoralMicroNet
{
    /// <summary>
    /// A whole Edge TPU-compiled .tflite model: the edgetpu-custom-op runs on the TPU through
    /// <see cref="EdgeTpuDriver"/>, the handful of ops around it run here on the CPU.
    /// Tensors are kept as raw little-endian bytes, indexed like the model's tensor table.
    /// </summary>
    public sealed class EdgeTpuModel
    {
        public TfLiteFile File { get; }
        public TfLiteSubgraphInfo Graph => File.Subgraphs[0];

        private readonly Dictionary<int, DarwinnPackage> _packages = new Dictionary<int, DarwinnPackage>();
        private readonly Dictionary<int, DetectionPostProcess> _postProcess = new Dictionary<int, DetectionPostProcess>();

        /// <summary>Per-op wall time of the last Run, in milliseconds.</summary>
        public Dictionary<string, double> LastTimings { get; } = new Dictionary<string, double>();

        private EdgeTpuModel(TfLiteFile file)
        {
            File = file;
            foreach (var op in Graph.Operators)
            {
                if (op.OpName == "edgetpu-custom-op")
                    _packages[op.Index] = DarwinnPackage.Parse(DarwinnPackage.ExtractFromCustomOptions(op.CustomOptions, out _)[0].bytes);
                else if (op.OpName == "TFLite_Detection_PostProcess")
                    _postProcess[op.Index] = DetectionPostProcess.FromCustomOptions(op.CustomOptions);
            }
        }

        public static EdgeTpuModel Load(string path) => new EdgeTpuModel(TfLiteFile.Load(path));

        public IEnumerable<DetectionPostProcess> PostProcessOps => _postProcess.Values;

        /// <summary>Shape of the first input as [height, width, channels] (from NHWC).</summary>
        public int InputHeight => InputShape[1];
        public int InputWidth => InputShape[2];
        public int InputChannels => InputShape.Length > 3 ? InputShape[3] : 1;
        private int[] InputShape => Graph.Tensors[Graph.Inputs[0]].Shape;

        /// <summary>True if the model ends in TFLite_Detection_PostProcess (SSD-style detector).</summary>
        public bool IsDetector => Graph.Operators.Any(o => o.OpName == "TFLite_Detection_PostProcess");

        /// <summary>
        /// Runs a detector on one image: <paramref name="pixels"/> is InputHeight x InputWidth x InputChannels
        /// bytes, row-major, RGB (the format the model was trained on). Boxes are normalised 0..1.
        /// </summary>
        public List<Detection> Detect(EdgeTpuDriver tpu, byte[] pixels, float minScore = 0f)
        {
            var op = Graph.Operators.FirstOrDefault(o => o.OpName == "TFLite_Detection_PostProcess")
                     ?? throw new InvalidOperationException("Model has no TFLite_Detection_PostProcess op");
            int expected = InputHeight * InputWidth * InputChannels;
            if (pixels.Length != expected) throw new ArgumentException($"Expected {expected} bytes ({InputHeight}x{InputWidth}x{InputChannels}), got {pixels.Length}");

            var t = Run(tpu, pixels);
            var boxes = AsFloats(t[op.Outputs[0]]);
            var classes = AsFloats(t[op.Outputs[1]]);
            var scores = AsFloats(t[op.Outputs[2]]);
            int n = (int)AsFloats(t[op.Outputs[3]])[0];

            var result = new List<Detection>(n);
            for (int i = 0; i < n; i++)
            {
                if (scores[i] < minScore) continue;
                result.Add(new Detection
                {
                    ClassId = (int)classes[i],
                    Score = scores[i],
                    Top = boxes[i * 4], Left = boxes[i * 4 + 1], Bottom = boxes[i * 4 + 2], Right = boxes[i * 4 + 3],
                });
            }
            return result;
        }

        /// <summary>Runs the model. <paramref name="inputs"/> are raw bytes for the graph inputs, in order.</summary>
        public byte[][] Run(EdgeTpuDriver tpu, params byte[][] inputs)
        {
            var t = new byte[Graph.Tensors.Count][];
            for (int i = 0; i < Graph.Tensors.Count; i++)
            {
                var data = File.GetBufferData(Graph.Tensors[i].Buffer);
                if (data.Count > 0) t[i] = data.ToArray();
            }
            for (int i = 0; i < Graph.Inputs.Length; i++) t[Graph.Inputs[i]] = inputs[i];

            LastTimings.Clear();
            var sw = new System.Diagnostics.Stopwatch();
            foreach (var op in Graph.Operators)
            {
                sw.Restart();
                RunOp(tpu, op, t);
                string key = $"[{op.Index}] {op.OpName}";
                LastTimings[key] = sw.Elapsed.TotalMilliseconds;
            }
            return t;
        }

        private void RunOp(EdgeTpuDriver tpu, TfLiteOperatorInfo op, byte[][] t)
        {
            switch (op.OpName)
            {
                case "edgetpu-custom-op": RunEdgeTpu(tpu, op, t); break;
                case "DEQUANTIZE": Dequantize(Graph.Tensors[op.Inputs[0]], t[op.Inputs[0]], out t[op.Outputs[0]]); break;
                case "QUANTIZE": Quantize(t[op.Inputs[0]], Graph.Tensors[op.Outputs[0]], out t[op.Outputs[0]]); break;
                case "RESHAPE":
                case "SQUEEZE": t[op.Outputs[0]] = t[op.Inputs[0]]; break;
                case "TFLite_Detection_PostProcess": RunPostProcess(op, t); break;
                default: throw new NotSupportedException($"CPU op '{op.OpName}' is not implemented yet");
            }
        }

        // ---------------- TPU ----------------

        private void RunEdgeTpu(EdgeTpuDriver tpu, TfLiteOperatorInfo op, byte[][] t)
        {
            var pkg = _packages[op.Index];
            var exe = pkg.Executables.First(e => e.Type != ExecutableType.ParameterCaching);

            var inputs = new Dictionary<string, byte[]>();
            for (int i = 0; i < exe.InputLayers.Count; i++)
            {
                var layer = exe.InputLayers[i];
                inputs[layer.Name] = SignAdjust(t[op.Inputs[i]], Graph.Tensors[op.Inputs[i]], layer);
            }

            var raw = tpu.Infer(pkg, inputs);

            for (int i = 0; i < exe.OutputLayers.Count; i++)
            {
                var layer = exe.OutputLayers[i];
                t[op.Outputs[i]] = SignAdjust(layer.ToLinear(raw[layer.Name]), Graph.Tensors[op.Outputs[i]], layer);
            }
        }

        /// <summary>
        /// The TPU speaks unsigned 8-bit. A TFLite int8 tensor with zero point z is the same data as
        /// a device uint8 with zero point z + 128, i.e. each byte with its top bit flipped.
        /// </summary>
        private static byte[] SignAdjust(byte[] data, TfLiteTensorInfo tensor, DarwinnLayer layer)
        {
            long zp = tensor.ZeroPoint != null && tensor.ZeroPoint.Length > 0 ? tensor.ZeroPoint[0] : 0;
            if (layer.BytesPerElement != 1 || layer.ZeroPoint == zp) return data;
            if (layer.ZeroPoint != zp + 128 && layer.ZeroPoint != zp - 128)
                throw new InvalidDataException($"Layer '{layer.Name}' zero point {layer.ZeroPoint} vs TFLite {zp}: unexpected");
            var r = new byte[data.Length];
            for (int i = 0; i < r.Length; i++) r[i] = (byte)(data[i] ^ 0x80);
            return r;
        }

        // ---------------- CPU ops ----------------

        public static void Dequantize(TfLiteTensorInfo q, byte[] src, out byte[] dst)
        {
            if (q.Scale == null || q.Scale.Length != 1) throw new NotSupportedException("Only per-tensor quantization");
            float scale = q.Scale[0];
            long zp = q.ZeroPoint?.Length > 0 ? q.ZeroPoint[0] : 0;
            dst = new byte[src.Length * 4];
            var f = new float[src.Length];
            switch (q.Type)
            {
                case TfLiteTensorType.Int8: for (int i = 0; i < src.Length; i++) f[i] = ((sbyte)src[i] - zp) * scale; break;
                case TfLiteTensorType.UInt8: for (int i = 0; i < src.Length; i++) f[i] = (src[i] - zp) * scale; break;
                default: throw new NotSupportedException("DEQUANTIZE from " + q.Type);
            }
            Buffer.BlockCopy(f, 0, dst, 0, dst.Length);
        }

        public static void Quantize(byte[] src, TfLiteTensorInfo q, out byte[] dst)
        {
            float scale = q.Scale[0];
            long zp = q.ZeroPoint?.Length > 0 ? q.ZeroPoint[0] : 0;
            var f = AsFloats(src);
            dst = new byte[f.Length];
            int lo = q.Type == TfLiteTensorType.Int8 ? -128 : 0, hi = q.Type == TfLiteTensorType.Int8 ? 127 : 255;
            for (int i = 0; i < f.Length; i++)
            {
                long v = (long)Math.Round(f[i] / scale, MidpointRounding.AwayFromZero) + zp;
                dst[i] = (byte)Math.Max(lo, Math.Min(hi, v));
            }
        }

        private void RunPostProcess(TfLiteOperatorInfo op, byte[][] t)
        {
            var pp = _postProcess[op.Index];
            var r = pp.Run(AsFloats(t[op.Inputs[0]]), AsFloats(t[op.Inputs[1]]), AsFloats(t[op.Inputs[2]]));
            t[op.Outputs[0]] = ToBytes(r.Boxes);
            t[op.Outputs[1]] = ToBytes(r.Classes);
            t[op.Outputs[2]] = ToBytes(r.Scores);
            t[op.Outputs[3]] = ToBytes(new float[] { r.Count });
        }

        public static float[] AsFloats(byte[] b)
        {
            var f = new float[b.Length / 4];
            Buffer.BlockCopy(b, 0, f, 0, f.Length * 4);
            return f;
        }

        public static byte[] ToBytes(float[] f)
        {
            var b = new byte[f.Length * 4];
            Buffer.BlockCopy(f, 0, b, 0, b.Length);
            return b;
        }
    }
}
