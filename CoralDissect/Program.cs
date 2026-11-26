// CoralDissect: pull an Edge TPU compiled .tflite apart without any native DLLs.
//
//   CoralDissect <model.tflite> [--dump <dir>] [--hints N]
//
// --dump writes each executable's instruction bitstreams, parameters and a
// field-offset listing to <dir> so you can stare at them in a hex editor.

using CoralMicroNet.Formats;

if (args.Length == 0)
{
    Console.WriteLine("usage: CoralDissect <model.tflite> [--dump <dir>] [--hints N]");
    return 1;
}

string path = args[0];
string dumpDir = null;
int maxHints = 40;
for (int i = 1; i < args.Length; i++)
{
    if (args[i] == "--dump" && i + 1 < args.Length) dumpDir = args[++i];
    else if (args[i] == "--hints" && i + 1 < args.Length) maxHints = int.Parse(args[++i]);
}

var model = TfLiteFile.Load(path);
Console.WriteLine($"== {Path.GetFileName(path)}  ({model.Data.Length:N0} bytes, schema v{model.Version})");
if (!string.IsNullOrEmpty(model.Description)) Console.WriteLine($"   description: {model.Description}");

int pkgCount = 0;
for (int s = 0; s < model.Subgraphs.Count; s++)
{
    var sg = model.Subgraphs[s];
    Console.WriteLine();
    Console.WriteLine($"-- subgraph {s} \"{sg.Name}\": {sg.Tensors.Count} tensors, {sg.Operators.Count} ops");
    Console.WriteLine("   inputs:");
    foreach (var t in sg.Inputs) Console.WriteLine("     " + sg.Tensors[t]);
    Console.WriteLine("   outputs:");
    foreach (var t in sg.Outputs) Console.WriteLine("     " + sg.Tensors[t]);

    Console.WriteLine("   ops (CPU unless marked TPU):");
    foreach (var op in sg.Operators)
    {
        bool tpu = op.IsCustom && op.OpName == "edgetpu-custom-op";
        Console.WriteLine($"     [{op.Index,3}] {(tpu ? "TPU" : "cpu")} {op.OpName,-32} in=[{string.Join(",", op.Inputs)}] out=[{string.Join(",", op.Outputs)}]" +
                          (op.CustomOptions.Length > 0 ? $" custom_options={op.CustomOptions.Length:N0}B" : ""));
    }

    foreach (var op in sg.Operators)
    {
        if (!op.IsCustom || op.CustomOptions.Length == 0) continue;

        Console.WriteLine();
        Console.WriteLine($"== custom op [{op.Index}] \"{op.OpName}\"");
        foreach (var t in op.Inputs) if (t >= 0) Console.WriteLine("   in  " + sg.Tensors[t]);
        foreach (var t in op.Outputs) if (t >= 0) Console.WriteLine("   out " + sg.Tensors[t]);

        var blobs = DarwinnPackage.ExtractFromCustomOptions(op.CustomOptions, out var mapSummary);
        Console.WriteLine("   custom_options (FlexBuffer map):");
        foreach (var kv in mapSummary.OrderBy(k => k.Key)) Console.WriteLine($"     \"{kv.Key}\" = {kv.Value}");

        foreach (var (key, bytes) in blobs)
        {
            var pkg = DarwinnPackage.Parse(bytes);
            int pkgIndex = pkgCount++;
            Console.WriteLine();
            Console.WriteLine($"   == DWN1 package from key {key} ({bytes.Length:N0} bytes)");
            Console.WriteLine($"      compiler: {pkg.CompilerVersion}   min_runtime: {pkg.MinRuntimeVersion}   virtual_chip_id: {pkg.VirtualChipId}");
            Console.WriteLine($"      model_identifier: {pkg.ModelIdentifier ?? "-"}   signature: {pkg.SignatureBytes} bytes");
            Console.WriteLine($"      executables: {pkg.Executables.Count}");

            for (int e = 0; e < pkg.Executables.Count; e++)
            {
                var x = pkg.Executables[e];
                Console.WriteLine();
                Console.WriteLine($"      -- executable {e}: {x.Type}  \"{x.Name}\"  chip={x.Chip}");
                Console.WriteLine($"         batch={x.BatchSize} scratch={x.ScratchSizeBytes:N0}B narrow_mem/tile={x.UsedNarrowMemoryBytesPerTile:N0}B est_cycles={x.EstimatedCycles:N0}");
                Console.WriteLine($"         parameters={x.Parameters.Length:N0}B  caching_token=0x{x.ParameterCachingToken:X16}  params_on_dram={x.UseTpuDramForParameters}");
                if (x.SerializedModel.Length > 0) Console.WriteLine($"         serialized_model={x.SerializedModel.Length:N0}B");

                Console.WriteLine($"         instruction bitstreams: {x.Bitstreams.Count}");
                for (int b = 0; b < x.Bitstreams.Count; b++)
                {
                    var bs = x.Bitstreams[b];
                    Console.WriteLine($"           [{b}] {bs.Bitstream.Length:N0}B, {bs.FieldOffsets.Count} patch points");
                    foreach (var g in bs.FieldOffsets.GroupBy(f => f.Meta.Desc + " " + f.Meta.Position))
                        Console.WriteLine($"               {g.Key,-40} x{g.Count()}  first bit {g.First().OffsetBit}");
                }

                Console.WriteLine("         input layers:");
                foreach (var l in x.InputLayers) Console.WriteLine("           " + l);
                Console.WriteLine("         output layers:");
                foreach (var l in x.OutputLayers)
                {
                    Console.WriteLine("           " + l);
                    if (l.Layout != null)
                        Console.WriteLine($"             layout: y->tile[{l.Layout.YCoordinateToLinearTileId?.Length}] x->tile[{l.Layout.XCoordinateToLinearTileId?.Length}] tiles={l.Layout.LinearizedTileByteOffset?.Length}");
                }

                Console.WriteLine($"         DMA hints: {x.DmaHints.Count} (fully_deterministic={x.DmaFullyDeterministic})");
                for (int h = 0; h < x.DmaHints.Count && h < maxHints; h++)
                    Console.WriteLine($"           {h,3}: {x.DmaHints[h]}");
                if (x.DmaHints.Count > maxHints) Console.WriteLine($"           ... {x.DmaHints.Count - maxHints} more (use --hints N)");

                if (dumpDir != null)
                {
                    string d = Path.Combine(dumpDir, $"pkg{pkgIndex}_exe{e}_{x.Type}");
                    Directory.CreateDirectory(d);
                    File.WriteAllBytes(Path.Combine(d, "parameters.bin"), x.Parameters);
                    for (int b = 0; b < x.Bitstreams.Count; b++)
                    {
                        File.WriteAllBytes(Path.Combine(d, $"bitstream{b}.bin"), x.Bitstreams[b].Bitstream);
                        File.WriteAllLines(Path.Combine(d, $"bitstream{b}_patches.txt"),
                            x.Bitstreams[b].FieldOffsets.Select(f => $"bit {f.OffsetBit,8} (byte {f.OffsetBit / 8,7} +{f.OffsetBit % 8})  {f.Meta}"));
                    }
                    File.WriteAllLines(Path.Combine(d, "dma_hints.txt"), x.DmaHints.Select((h, i) => $"{i,4}: {h}"));
                    Console.WriteLine($"         dumped to {d}");
                }
            }
        }
    }
}

if (pkgCount == 0) Console.WriteLine("\n(no Edge TPU package found: this model would run entirely on CPU)");
return 0;
