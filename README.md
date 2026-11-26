# CoralMicroNet

Drive a **Google Coral USB Accelerator** (Edge TPU) from pure C#: no `edgetpu.dll`, no
`tensorflowlite_c.dll`, no Python. The library reads the compiled `.tflite` model itself, loads the
dongle's firmware, talks to the chip over USB, and runs the few CPU-side ops around the TPU graph.

```
accelerator ready in 870 ms         <- cold dongle: firmware upload, reset, chip init (no admin)
person.bmp: detect 12 ms            <- SSD MobileNet v2, steady state
  person             76%
```

Outputs are bit-exact with Google's runtime (verified tensor by tensor on SSD MobileNet v2 COCO).

> **Status:** a working hack, not a product. Windows x64 only so far. One model family (SSD detectors
> with `TFLite_Detection_PostProcess`) is wired up end to end. Expect rough edges.

## Using it

```csharp
using CoralMicroNet;

var model = EdgeTpuModel.Load("ssd_mobilenet_v2_coco_quant_postprocess_edgetpu.tflite");
using var tpu = CoralUsbAccelerator.Open();           // finds the dongle, loads firmware if needed

byte[] rgb = /* model.InputHeight x model.InputWidth x 3 bytes, RGB */;
foreach (var d in model.Detect(tpu, rgb, minScore: 0.4f))
    Console.WriteLine(d);                              // class id, score, box (0..1)
```

The core library only deals in bytes. `CoralDetect` shows how to feed it real images with SkiaSharp:

```
dotnet run --project CoralDetect -- model_edgetpu.tflite photo.jpg --min 0.4
```

## Requirements

- A Coral USB Accelerator.
- Windows x64, .NET 8 (the library itself targets `netstandard2.0`).
- The Coral USB drivers from the [Edge TPU runtime for Windows](https://coral.ai/docs/accelerator/get-started/):
  - WinUSB bindings for the dongle in both modes (`1a6e:089a` bootloader, `18d1:9302` running).
  - UsbDk, used to reset the device without administrator rights. Without UsbDk, bring-up falls back
    to a hub port cycle, which needs admin.
- Firmware: nothing to do. The dongle's firmware (`apex_latest_single_ep.bin` from
  [libedgetpu](https://github.com/google-coral/libedgetpu)) is embedded in the library and checked
  against the git hash of the published file. To use a different image, pass its path to
  `CoralUsbAccelerator.Open(path)`. `edgetpu.dll` is not needed; if it's installed, it's only a
  last-resort source of the firmware (`CoralUsbTool firmware` can also extract it from there).
- Models must be compiled with `edgetpu_compiler`. This project replaces the runtime, not the compiler.

## How it works

| Stage | What happens |
|---|---|
| Model | `.tflite` (FlatBuffers) → `edgetpu-custom-op` → FlexBuffer options → `DWN1` package → executables: instruction bitstreams, weights, DMA plan, layer layouts |
| Bring-up | Dongle boots as a DFU bootloader (`1a6e:089a`). Firmware goes in over DFU, then a USB bus reset; it re-enumerates as `18d1:9302` |
| Chip init | ~50 vendor control transfers to the chip's registers (`bmRequestType 0x40/0xC0`; `bRequest` 1 = 32-bit, 0 = 64-bit; address split over `wValue`/`wIndex`) |
| Inference | Patch buffer addresses into the instructions, then follow the DMA plan on bulk `0x01`: `[u32 length][tag]` header + data (0 = instructions, 1 = input, 2 = weights). Outputs come back on `0x81`, completion events on `0x82` |
| Outputs | Undo the TPU's tile layout, flip uint8 to int8 (`^ 0x80`), then CPU ops: DEQUANTIZE, detection post-processing (box decode + NMS) |

## Projects

| Project | What it is |
|---|---|
| `CoralMicroNet` | The library: format readers, USB/DFU/UsbDk, the Edge TPU driver, CPU ops, `EdgeTpuModel` |
| `CoralDetect` | Sample: object detection on image files (SkiaSharp) |
| `CoralDissect` | Dumps what's inside an Edge TPU `.tflite`: executables, patch points, DMA plan, layers |
| `CoralUsbTool` | Bring-up and debugging: `info`, `firmware`, `flash`, `todfu`, `reset`, `regs`, `infer`, `run` |
| `CoralCapture` | Decodes USBPcap captures of the dongle's traffic |
| `TestCoralMicroNet` | Reference harness that runs Google's runtime to produce outputs to compare against (needs `tensorflowlite_c.dll`, not included) |

The `CoralMicroNet` library has no NuGet dependencies; it only P/Invokes Windows itself
(SetupAPI, WinUSB, kernel32).

## License

[Apache License 2.0](LICENSE).

Third-party file: `CoralMicroNet/Firmware/apex_latest_single_ep.bin` is the Coral USB Accelerator
firmware from Google's [libedgetpu](https://github.com/google-coral/libedgetpu) (`driver/usb/`),
redistributed unmodified under that project's Apache 2.0 license.

## Credits

Built by reading [libedgetpu](https://github.com/google-coral/libedgetpu) (Apache 2.0), the Edge TPU
runtime's open-source driver, and [UsbDk](https://github.com/daynix/UsbDk) (Apache 2.0). The chip
init sequence was recorded from libedgetpu's own verbose log. Not affiliated with or endorsed by
Google; "Coral" and "Edge TPU" are Google's trademarks.
