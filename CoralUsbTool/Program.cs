// CoralUsbTool: talk to the Coral USB Accelerator with nothing but winusb.dll.
//
//   CoralUsbTool firmware [--from <edgetpu.dll>] [--out <dir>]   extract + verify firmware images
//   CoralUsbTool info                                            list devices and descriptors
//   CoralUsbTool flash --fw <apex_latest_single_ep.bin>          DFU -> port reset -> app mode

using CoralMicroNet.Usb;

CoralDfu.Log = s => Console.WriteLine("  " + s);

string Arg(string name, string def)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
}

string cmd = args.Length > 0 ? args[0] : "info";
try
{
    switch (cmd)
    {
        case "firmware":
        {
            string from = Arg("--from", Path.Combine(Environment.SystemDirectory, "edgetpu.dll"));
            string outDir = Arg("--out", ".");
            var data = File.ReadAllBytes(from);
            Console.WriteLine($"scanning {from} ({data.Length:N0} bytes)");
            foreach (var fw in CoralDfu.Known)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                int foundAt = -1;
                var img = CoralDfu.ExtractFirmware(data, fw, p => { if (p < 0) foundAt = -p - 1; });
                if (img == null)
                {
                    Console.WriteLine($"  {fw.Name}: not found ({sw.Elapsed.TotalSeconds:F1}s)");
                    continue;
                }
                Directory.CreateDirectory(outDir);
                string path = Path.Combine(outDir, fw.Name);
                File.WriteAllBytes(path, img);
                Console.WriteLine($"  {fw.Name}: found at 0x{foundAt:X} ({fw.Size} bytes, git sha {fw.GitBlobSha1[..10]} matches) -> {path}  ({sw.Elapsed.TotalSeconds:F1}s)");
            }
            break;
        }

        case "info":
        {
            foreach (var (label, guid) in new[] { ("DFU mode (1a6e:089a)", CoralDfu.DfuInterfaceGuid), ("App mode (18d1:9302)", CoralDfu.AppInterfaceGuid) })
            {
                var list = WinUsbDevice.Enumerate(guid);
                Console.WriteLine($"{label}: {list.Count} device(s)");
                foreach (var info in list)
                {
                    Console.WriteLine("  " + info);
                    using var dev = WinUsbDevice.Open(info);
                    var dd = dev.GetDeviceDescriptor();
                    Console.WriteLine($"  VID {dd[8] | dd[9] << 8:X4} PID {dd[10] | dd[11] << 8:X4} bcdUSB {dd[2] | dd[3] << 8:X4} bcdDevice {dd[12] | dd[13] << 8:X4} speed {dev.Speed}");
                    Console.Write(CoralDfu.DescribeConfig(dev.GetConfigDescriptor()));
                    if (guid == CoralDfu.DfuInterfaceGuid)
                    {
                        var d = CoralDfu.FindDfuDescriptor(dev.GetConfigDescriptor());
                        if (d != null) Console.WriteLine("  DFU status: " + CoralDfu.GetStatus(dev, d));
                    }
                }
            }
            break;
        }

        case "flash":
        {
            string fwPath = Arg("--fw", "apex_latest_single_ep.bin");
            var fw = File.ReadAllBytes(fwPath);
            Console.WriteLine($"firmware {fwPath}: {fw.Length} bytes, git sha {CoralDfu.GitBlobSha1(fw, 0, fw.Length)}");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var app = CoralDfu.BringUp(fw);
            Console.WriteLine($"done in {sw.ElapsedMilliseconds} ms");

            using var dev = WinUsbDevice.Open(app);
            var dd = dev.GetDeviceDescriptor();
            Console.WriteLine($"VID {dd[8] | dd[9] << 8:X4} PID {dd[10] | dd[11] << 8:X4} bcdDevice {dd[12] | dd[13] << 8:X4} speed {dev.Speed}");
            Console.Write(CoralDfu.DescribeConfig(dev.GetConfigDescriptor()));
            break;
        }

        case "run":
        {
            // CoralUsbTool run <model.tflite> [--ref <dir>] [--input <raw.bin>] [--runs N]
            var model = CoralMicroNet.EdgeTpuModel.Load(args[1]);
            string refDir = Arg("--ref", null);
            int runs = int.Parse(Arg("--runs", "1"));
            var g = model.Graph;
            foreach (var pp in model.PostProcessOps) Console.WriteLine("post-process: " + pp);

            string inPath = Arg("--input", refDir != null ? Path.Combine(refDir, "input.bin") : null);
            byte[] input;
            if (inPath != null && File.Exists(inPath)) input = File.ReadAllBytes(inPath);
            else
            {
                input = new byte[g.Tensors[g.Inputs[0]].Shape.Aggregate(1, (a, b) => a * b)];
                for (int i = 0; i < input.Length; i++) input[i] = (byte)((i / 3) % 300 * 255 / 299);
            }

            using var drv = new EdgeTpuDriver(ApexUsbDevice.OpenFirst());
            drv.Open();
            byte[][] t = null;
            for (int r = 0; r < runs; r++)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                t = model.Run(drv, input);
                Console.WriteLine($"run {r}: {sw.Elapsed.TotalMilliseconds:F1} ms  ({string.Join(", ", model.LastTimings.Select(kv => $"{kv.Key} {kv.Value:F2}"))})");
            }
            drv.Close();

            if (refDir != null)
            {
                Console.WriteLine("tensor comparison vs official runtime:");
                for (int i = 0; i < t.Length; i++)
                {
                    string rp = Path.Combine(refDir, $"tensor{i}.bin");
                    if (!File.Exists(rp) || t[i] == null) continue;
                    var want = File.ReadAllBytes(rp);
                    var info = g.Tensors[i];
                    string verdict;
                    if (want.Length != t[i].Length) verdict = $"SIZE {t[i].Length} vs {want.Length}";
                    else if (want.AsSpan().SequenceEqual(t[i])) verdict = "identical";
                    else if (info.Type == CoralMicroNet.Formats.TfLiteTensorType.Float32)
                    {
                        var a = CoralMicroNet.EdgeTpuModel.AsFloats(t[i]); var b = CoralMicroNet.EdgeTpuModel.AsFloats(want);
                        int diff = 0; float maxd = 0;
                        for (int k = 0; k < a.Length; k++) { float d = Math.Abs(a[k] - b[k]); if (d > 0) diff++; maxd = Math.Max(maxd, d); }
                        verdict = $"{diff}/{a.Length} floats differ, max |diff| {maxd:G3}";
                    }
                    else verdict = $"{t[i].Zip(want).Count(p => p.First != p.Second)}/{want.Length} bytes differ";
                    Console.WriteLine($"  #{i,-2} {info.Type,-8} {verdict,-40} {(info.Name.Length > 40 ? info.Name[..40] + "…" : info.Name)}");
                }
            }

            // Detections (outputs of the post-process op, if present)
            var ppOp = g.Operators.FirstOrDefault(o => o.OpName == "TFLite_Detection_PostProcess");
            if (ppOp != null)
            {
                var boxes = CoralMicroNet.EdgeTpuModel.AsFloats(t[ppOp.Outputs[0]]);
                var cls = CoralMicroNet.EdgeTpuModel.AsFloats(t[ppOp.Outputs[1]]);
                var scores = CoralMicroNet.EdgeTpuModel.AsFloats(t[ppOp.Outputs[2]]);
                int n = (int)CoralMicroNet.EdgeTpuModel.AsFloats(t[ppOp.Outputs[3]])[0];
                Console.WriteLine($"{n} detections:");
                for (int k = 0; k < n; k++)
                    Console.WriteLine($"  class {cls[k],3}  score {scores[k]:F4}  box y0={boxes[k * 4]:F3} x0={boxes[k * 4 + 1]:F3} y1={boxes[k * 4 + 2]:F3} x1={boxes[k * 4 + 3]:F3}");
            }
            break;
        }

        case "infer":
        {
            // CoralUsbTool infer <model.tflite> [--ref <dir from TestCoralMicroNet --dump>] [--runs N] [--trace]
            string modelPath = args[1];
            string refDir = Arg("--ref", null);
            int runs = int.Parse(Arg("--runs", "1"));

            var model = CoralMicroNet.Formats.TfLiteFile.Load(modelPath);
            var sg = model.Subgraphs[0];
            var op = sg.Operators.First(o => o.OpName == "edgetpu-custom-op");
            var blob = CoralMicroNet.Formats.DarwinnPackage.ExtractFromCustomOptions(op.CustomOptions, out _)[0].bytes;
            var pkg = CoralMicroNet.Formats.DarwinnPackage.Parse(blob);
            var exe = pkg.Executables.First(e => e.Type != CoralMicroNet.Formats.ExecutableType.ParameterCaching);

            byte[] input;
            if (refDir != null && File.Exists(Path.Combine(refDir, "input.bin"))) input = File.ReadAllBytes(Path.Combine(refDir, "input.bin"));
            else
            {
                input = new byte[exe.InputLayers[0].SizeBytes];
                for (int i = 0; i < input.Length; i++) input[i] = (byte)((i / 3) % 300 * 255 / 299); // same gradient as TestCoralMicroNet
            }

            using var drv = new EdgeTpuDriver(ApexUsbDevice.OpenFirst());
            drv.Log = s => Console.WriteLine(s);
            if (args.Contains("--trace")) drv.Device.Trace = s => Console.WriteLine("    " + s);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            drv.Open();
            Console.WriteLine($"chip open: {sw.ElapsedMilliseconds} ms");

            Dictionary<string, byte[]> raw = null;
            for (int r = 0; r < runs; r++)
            {
                sw.Restart();
                raw = drv.Infer(pkg, new Dictionary<string, byte[]> { [exe.InputLayers[0].Name] = input });
                Console.WriteLine($"run {r}: {sw.Elapsed.TotalMilliseconds:F1} ms");
                if (r == 0) drv.Log = s => { if (!s.StartsWith("  ")) Console.WriteLine(s); };
            }

            // Map TPU outputs back to the TFLite tensors the custom op produces (same order).
            for (int i = 0; i < exe.OutputLayers.Count; i++)
            {
                var layer = exe.OutputLayers[i];
                var lin = layer.ToLinear(raw[layer.Name]);
                File.WriteAllBytes($"ours_{i}_{layer.Name}.bin", lin);
                var t = sg.Tensors[op.Outputs[i]];
                Console.WriteLine($"output '{layer.Name}': raw {raw[layer.Name].Length} B -> linear {lin.Length} B; device zp={layer.ZeroPoint}, tflite {t}");
                Console.WriteLine($"  first 16 raw   : {BitConverter.ToString(raw[layer.Name], 0, 16)}");
                Console.WriteLine($"  first 16 linear: {BitConverter.ToString(lin, 0, 16)}");

                if (refDir == null) continue;
                // Compare: reference int8 tensor if it survived, else its dequantized float successor.
                string refInt8 = Path.Combine(refDir, $"tensor{op.Outputs[i]}.bin");
                var deq = sg.Operators.FirstOrDefault(o => o.Inputs.Contains(op.Outputs[i]) && o.OpName == "DEQUANTIZE");
                string refFloat = deq != null ? Path.Combine(refDir, $"tensor{deq.Outputs[0]}.bin") : null;
                float scale = t.Scale[0]; long zp = t.ZeroPoint[0];
                if (refFloat != null && File.Exists(refFloat))
                {
                    var f = File.ReadAllBytes(refFloat);
                    int n = f.Length / 4, exact = 0, xorExact = 0;
                    for (int k = 0; k < n && k < lin.Length; k++)
                    {
                        float want = BitConverter.ToSingle(f, k * 4);
                        float asInt8 = ((sbyte)lin[k] - zp) * scale;              // device byte is already int8
                        float asUint8 = ((sbyte)(lin[k] ^ 0x80) - zp) * scale;    // device byte is uint8 (zp + 128)
                        if (Math.Abs(asInt8 - want) < scale / 2) exact++;
                        if (Math.Abs(asUint8 - want) < scale / 2) xorExact++;
                    }
                    Console.WriteLine($"  vs official {Path.GetFileName(refFloat)}: {exact}/{n} match as int8, {xorExact}/{n} match as uint8^0x80");
                }
                else if (File.Exists(refInt8))
                {
                    var q = File.ReadAllBytes(refInt8);
                    int same = 0, sameXor = 0;
                    for (int k = 0; k < q.Length && k < lin.Length; k++) { if (q[k] == lin[k]) same++; if (q[k] == (lin[k] ^ 0x80)) sameXor++; }
                    Console.WriteLine($"  vs official {Path.GetFileName(refInt8)}: {same}/{q.Length} identical, {sameXor}/{q.Length} identical after ^0x80");
                }
            }
            drv.Close();
            break;
        }

        case "regs":
        {
            // Read-only check against values seen in the official runtime's verbose log.
            using var dev = ApexUsbDevice.OpenFirst();
            dev.Trace = s => Console.WriteLine("  " + s);
            Console.WriteLine($"speed {dev.Usb.Speed}");
            uint[] r32 = { 0x1A000, 0x1A30C, 0x1A314, 0x1A318, 0x1A0D4, 0x1A0D8, 0x1A704, 0x1A33C };
            uint[] r64 = { 0x44018, 0x48788, 0x40020, 0x4C148, 0x4C058 };
            foreach (var a in r32) dev.ReadRegister32(a);
            foreach (var a in r64) dev.ReadRegister64(a);
            break;
        }

        case "detach":
        {
            var info = WinUsbDevice.Enumerate(CoralDfu.DfuInterfaceGuid).FirstOrDefault();
            if (info == null) { Console.WriteLine("no DFU-mode device"); return 1; }
            using (var dev = WinUsbDevice.Open(info))
            {
                var d = CoralDfu.FindDfuDescriptor(dev.GetConfigDescriptor());
                Console.WriteLine("before: " + CoralDfu.GetStatus(dev, d));
                CoralDfu.ClearStatus(dev, d);
                Console.WriteLine("after CLRSTATUS: " + CoralDfu.GetStatus(dev, d));
                try { dev.ControlOut(0x21, 0 /*DFU_DETACH*/, 1000, d.InterfaceNumber, null, 0); Console.WriteLine("DETACH accepted"); }
                catch (Exception ex) { Console.WriteLine("DETACH: " + ex.Message); }
            }
            for (int i = 0; i < 12; i++)
            {
                Thread.Sleep(500);
                int a = WinUsbDevice.Enumerate(CoralDfu.AppInterfaceGuid).Count, f = WinUsbDevice.Enumerate(CoralDfu.DfuInterfaceGuid).Count;
                Console.WriteLine($"  t+{(i + 1) * 500}ms  dfu={f} app={a}");
                if (a > 0) break;
            }
            break;
        }

        case "todfu":
        {
            Console.WriteLine("now in DFU mode: " + CoralDfu.ReturnToDfu());
            break;
        }

        case "reset":
        {
            var list = WinUsbDevice.Enumerate(CoralDfu.DfuInterfaceGuid);
            list.AddRange(WinUsbDevice.Enumerate(CoralDfu.AppInterfaceGuid));
            if (list.Count == 0) { Console.WriteLine("no Coral device"); return 1; }
            bool app = list[0].Path.Contains("pid_9302");
            Console.WriteLine("resetting " + list[0]);
            CoralDfu.ResetDevice(list[0], app ? CoralDfu.AppVid : CoralDfu.DfuVid, app ? CoralDfu.AppPid : CoralDfu.DfuPid);
            Thread.Sleep(3000);
            Console.WriteLine($"DFU devices: {WinUsbDevice.Enumerate(CoralDfu.DfuInterfaceGuid).Count}, app devices: {WinUsbDevice.Enumerate(CoralDfu.AppInterfaceGuid).Count}");
            break;
        }

        default:
            Console.WriteLine("commands: firmware | info | flash | reset");
            return 1;
    }
}
catch (Exception ex)
{
    Console.WriteLine($"ERROR: {ex.GetType().Name}: {ex.Message}");
    return 2;
}
return 0;
