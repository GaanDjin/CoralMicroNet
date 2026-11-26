// CoralDetect: object detection on real images with the Coral USB Accelerator.
// SkiaSharp handles the pictures; CoralMicroNet only ever sees RGB bytes.
//
//   CoralDetect <model_edgetpu.tflite> <image> [image...] [--min 0.4] [--out dir] [--labels file] [--fw firmware.bin]
//
// Writes <image>_detected.png next to each input (or into --out) with boxes drawn on it.

using System.Diagnostics;
using CoralMicroNet;
using SkiaSharp;

if (args.Length < 2)
{
    Console.WriteLine("usage: CoralDetect <model_edgetpu.tflite> <image> [image...] [--min 0.4] [--out dir] [--labels file] [--fw firmware.bin]");
    return 1;
}

var opts = new Dictionary<string, string>();
var files = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i].StartsWith("--") && i + 1 < args.Length) opts[args[i]] = args[++i];
    else files.Add(args[i]);
}
string modelPath = files[0];
var images = files.Skip(1).ToList();
float minScore = float.Parse(opts.GetValueOrDefault("--min", "0.4"), System.Globalization.CultureInfo.InvariantCulture);
string outDir = opts.GetValueOrDefault("--out");
var labels = LoadLabels(opts.GetValueOrDefault("--labels", Path.Combine(AppContext.BaseDirectory, "coco_labels.txt")));

var model = EdgeTpuModel.Load(modelPath);
if (!model.IsDetector) { Console.WriteLine("This sample needs an SSD-style detection model (with TFLite_Detection_PostProcess)."); return 1; }
Console.WriteLine($"model: {Path.GetFileName(modelPath)}, input {model.InputWidth}x{model.InputHeight}x{model.InputChannels}");

var sw = Stopwatch.StartNew();
using var tpu = CoralUsbAccelerator.Open(opts.GetValueOrDefault("--fw"), s => { if (!s.StartsWith("  ")) Console.WriteLine("  " + s); });
Console.WriteLine($"accelerator ready in {sw.ElapsedMilliseconds} ms");

foreach (var path in images)
{
    using var original = SKBitmap.Decode(path);
    if (original == null) { Console.WriteLine($"{path}: can't decode"); continue; }

    // Model input: squash to WxH (what the SSD was trained with), RGB bytes, no alpha.
    sw.Restart();
    var pixels = ToModelInput(original, model.InputWidth, model.InputHeight);
    double tPrep = sw.Elapsed.TotalMilliseconds;

    sw.Restart();
    var detections = model.Detect(tpu, pixels, minScore);
    double tInfer = sw.Elapsed.TotalMilliseconds;

    Console.WriteLine($"\n{Path.GetFileName(path)} ({original.Width}x{original.Height}): prep {tPrep:F1} ms, detect {tInfer:F1} ms, {detections.Count} object(s) >= {minScore:P0}");
    foreach (var d in detections)
        Console.WriteLine($"  {Label(d.ClassId),-16} {d.Score,5:P0}  at ({d.Left * original.Width:F0},{d.Top * original.Height:F0})-({d.Right * original.Width:F0},{d.Bottom * original.Height:F0})");

    string outPath = Path.Combine(outDir ?? Path.GetDirectoryName(Path.GetFullPath(path))!,
                                  Path.GetFileNameWithoutExtension(path) + "_detected.png");
    if (outDir != null) Directory.CreateDirectory(outDir);
    SaveAnnotated(original, detections, outPath);
    Console.WriteLine($"  -> {outPath}");
}
return 0;

string Label(int id) => labels.TryGetValue(id, out var name) ? name : $"class {id}";

static byte[] ToModelInput(SKBitmap src, int w, int h)
{
    using var resized = src.Resize(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul),
                                   new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
    var rgba = resized.Bytes;
    var rgb = new byte[w * h * 3];
    for (int i = 0, j = 0; i < rgb.Length; i += 3, j += 4)
    {
        rgb[i] = rgba[j];
        rgb[i + 1] = rgba[j + 1];
        rgb[i + 2] = rgba[j + 2];
    }
    return rgb;
}

void SaveAnnotated(SKBitmap original, List<Detection> detections, string outPath)
{
    using var surface = SKSurface.Create(new SKImageInfo(original.Width, original.Height));
    var canvas = surface.Canvas;
    using (var src = SKImage.FromBitmap(original)) canvas.DrawImage(src, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest), null);

    float stroke = Math.Max(2, original.Width / 300f);
    using var font = new SKFont(SKTypeface.Default, Math.Max(12, original.Width / 40f));
    SKColor[] palette = { SKColors.Lime, SKColors.Orange, SKColors.Cyan, SKColors.Magenta, SKColors.Yellow, SKColors.Red };

    foreach (var d in detections)
    {
        var color = palette[d.ClassId % palette.Length];
        var rect = new SKRect(d.Left * original.Width, d.Top * original.Height, d.Right * original.Width, d.Bottom * original.Height);
        using var box = new SKPaint { Color = color, Style = SKPaintStyle.Stroke, StrokeWidth = stroke, IsAntialias = true };
        canvas.DrawRect(rect, box);

        string text = $"{Label(d.ClassId)} {d.Score:P0}";
        float tw = font.MeasureText(text);
        float th = font.Size * 1.2f;
        float ty = Math.Max(rect.Top, th);
        using var bg = new SKPaint { Color = color, Style = SKPaintStyle.Fill };
        canvas.DrawRect(new SKRect(rect.Left, ty - th, rect.Left + tw + 6, ty), bg);
        using var fg = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        canvas.DrawText(text, rect.Left + 3, ty - font.Size * 0.25f, SKTextAlign.Left, font, fg);
    }

    using var image = surface.Snapshot();
    using var data = image.Encode(SKEncodedImageFormat.Png, 90);
    using var fs = File.Create(outPath);
    data.SaveTo(fs);
}

static Dictionary<int, string> LoadLabels(string path)
{
    var d = new Dictionary<int, string>();
    if (!File.Exists(path)) return d;
    foreach (var line in File.ReadAllLines(path))
    {
        var parts = line.Trim().Split(' ', 2);
        if (parts.Length == 2 && int.TryParse(parts[0], out int id)) d[id] = parts[1];
    }
    return d;
}
