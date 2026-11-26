// Reference harness: runs inference through Google's stack (tensorflowlite_c.dll + edgetpu.dll)
// to produce reference outputs (--dump) and a verbose driver trace (--verbose 10) to compare
// CoralMicroNet against. Needs tensorflowlite_c.dll (TFLite C API, x64) next to the exe and the
// Edge TPU runtime (edgetpu.dll) installed; neither is part of this repo.
//
//   TestCoralMicroNet <model_edgetpu.tflite> [--runs N] [--verbose 0-10] [--dump dir]

using System.Runtime.InteropServices;

string? modelPath = args.Where((a, i) => !a.StartsWith("--") && (i == 0 || !args[i - 1].StartsWith("--"))).FirstOrDefault();
if (modelPath == null) { Console.WriteLine("usage: TestCoralMicroNet <model_edgetpu.tflite> [--runs N] [--verbose 0-10] [--dump dir]"); return 1; }
int runs = args.Contains("--runs") ? int.Parse(args[Array.IndexOf(args, "--runs") + 1]) : 2;

void Mark(string s) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {s}");

Native.edgetpu_verbosity(args.Contains("--verbose") ? int.Parse(args[Array.IndexOf(args, "--verbose") + 1]) : 0);
Mark("edgetpu " + Marshal.PtrToStringAnsi(Native.edgetpu_version()));
Mark("tflite  " + Marshal.PtrToStringAnsi(Native.TfLiteVersion()));

IntPtr devs = Native.edgetpu_list_devices(out nuint nDev);
if (nDev == 0) { Mark("no Edge TPU found"); return 1; }
int devType = Marshal.ReadInt32(devs);
string devPath = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(devs, 8)) ?? "";
Mark($"device type={devType} path={devPath}");

IntPtr model = Native.TfLiteModelCreateFromFile(modelPath);
if (model == IntPtr.Zero) { Mark("model load failed"); return 1; }

Mark("creating delegate (this is where DFU + chip init happen)");
IntPtr del = Native.edgetpu_create_delegate(devType, devPath, IntPtr.Zero, 0);
if (del == IntPtr.Zero) { Mark("edgetpu_create_delegate failed"); return 1; }

IntPtr opts = Native.TfLiteInterpreterOptionsCreate();
Native.TfLiteInterpreterOptionsSetNumThreads(opts, 1);
Native.TfLiteInterpreterOptionsAddDelegate(opts, AbiShim.Wrap(del));

Mark("creating interpreter (delegate Prepare; parameters may be cached to the TPU here)");
IntPtr interp = Native.TfLiteInterpreterCreate(model, opts);
if (interp == IntPtr.Zero) { Mark("interpreter create failed"); return 1; }
Check(Native.TfLiteInterpreterAllocateTensors(interp), "AllocateTensors");

// Synthetic input: a horizontal gradient. Recognisable in a hex dump of the capture.
IntPtr input = Native.TfLiteInterpreterGetInputTensor(interp, 0);
int inSize = (int)Native.TfLiteTensorByteSize(input);
var img = new byte[inSize];
for (int i = 0; i < inSize; i++) img[i] = (byte)((i / 3) % 300 * 255 / 299);
Check(Native.TfLiteTensorCopyFromBuffer(input, img, (nuint)inSize), "CopyFromBuffer");
Mark($"input '{Marshal.PtrToStringAnsi(Native.TfLiteTensorName(input))}' {inSize} bytes, first bytes {BitConverter.ToString(img, 0, 12)}");

for (int r = 0; r < runs; r++)
{
    Mark($"invoke #{r} start");
    Check(Native.TfLiteInterpreterInvoke(interp), "Invoke");
    Mark($"invoke #{r} done");
}

int nOut = Native.TfLiteInterpreterGetOutputTensorCount(interp);
for (int o = 0; o < nOut; o++)
{
    IntPtr t = Native.TfLiteInterpreterGetOutputTensor(interp, o);
    int size = (int)Native.TfLiteTensorByteSize(t);
    var buf = new byte[size];
    Native.TfLiteTensorCopyToBuffer(t, buf, (nuint)size);
    var f = new float[Math.Min(size / 4, 8)];
    Buffer.BlockCopy(buf, 0, f, 0, f.Length * 4);
    Mark($"output {o} '{Marshal.PtrToStringAnsi(Native.TfLiteTensorName(t))}' {size}B: {string.Join(", ", f.Select(v => v.ToString("G4")))}");
}

// --dump <dir>: save input + intermediate tensors (by subgraph index) for comparing with our own driver.
if (args.Contains("--dump"))
{
    string dumpDir = args[Array.IndexOf(args, "--dump") + 1];
    Directory.CreateDirectory(dumpDir);
    File.WriteAllBytes(Path.Combine(dumpDir, "input.bin"), img);
    int nTensors = CoralMicroNet.Formats.TfLiteFile.Load(modelPath).Subgraphs[0].Tensors.Count;
    for (int ti = 0; ti < nTensors; ti++)
    {
        IntPtr t = Native.TfLiteInterpreterGetTensor(interp, ti);
        if (t == IntPtr.Zero) continue;
        int size = (int)Native.TfLiteTensorByteSize(t);
        if (size == 0 || Native.TfLiteTensorData(t) == IntPtr.Zero) continue;
        var buf = new byte[size];
        Marshal.Copy(Native.TfLiteTensorData(t), buf, 0, size);
        File.WriteAllBytes(Path.Combine(dumpDir, $"tensor{ti}.bin"), buf);
        Mark($"dumped tensor {ti} '{Marshal.PtrToStringAnsi(Native.TfLiteTensorName(t))}' {size}B");
    }
}

Native.TfLiteInterpreterDelete(interp);
Native.TfLiteInterpreterOptionsDelete(opts);
Native.edgetpu_free_delegate(del);
Native.TfLiteModelDelete(model);
Native.edgetpu_free_devices(devs);
Mark("done");
return 0;

static void Check(int status, string what)
{
    if (status != 0) throw new Exception($"{what} returned TfLiteStatus {status}");
}

/// <summary>
/// edgetpu.dll (2021) was built against TFLite ~2.5; we run TFLite 2.18. Between those,
/// TfLiteRegistration grew from 64 bytes (init, free, prepare, invoke, profiling_string,
/// builtin_code, custom_name, version) to include registration_external, async_kernel and
/// inplace_operator, and TfLiteDelegate gained opaque_delegate_builder. This shim:
///  - presents a 2.18-sized TfLiteDelegate that forwards to edgetpu's callbacks, and
///  - during edgetpu's Prepare, hooks context->ReplaceNodeSubsetsWithDelegateKernels to
///    copy its 64-byte registration into a zeroed, full-size one.
/// </summary>
static unsafe class AbiShim
{
    const int OldRegistrationSize = 64;
    const int NewRegistrationSize = 128;               // generous; extra fields stay zero
    const int CtxReplaceNodeSubsetsOffset = 8 * 8;     // 9th field of TfLiteContext

    static IntPtr _edgetpu;                            // edgetpu's own (old-layout) delegate
    static IntPtr _wrapper;                            // our new-layout delegate
    static IntPtr _origReplace;

    public static IntPtr Wrap(IntPtr edgetpuDelegate)
    {
        _edgetpu = edgetpuDelegate;
        // TfLiteDelegate (2.18): data_, Prepare, CopyFromBufferHandle, CopyToBufferHandle,
        // FreeBufferHandle, int64 flags, opaque_delegate_builder
        _wrapper = Marshal.AllocHGlobal(7 * 8);
        for (int i = 0; i < 6; i++) Marshal.WriteIntPtr(_wrapper, i * 8, Marshal.ReadIntPtr(_edgetpu, i * 8));
        Marshal.WriteIntPtr(_wrapper, 1 * 8, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int>)&Prepare);
        Marshal.WriteIntPtr(_wrapper, 6 * 8, IntPtr.Zero);
        return _wrapper;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    static int Prepare(IntPtr context, IntPtr _)
    {
        IntPtr slot = context + CtxReplaceNodeSubsetsOffset;
        _origReplace = Marshal.ReadIntPtr(slot);
        Marshal.WriteIntPtr(slot, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, int>)&Replace);
        try
        {
            var edgetpuPrepare = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int>)Marshal.ReadIntPtr(_edgetpu, 8);
            return edgetpuPrepare(context, _edgetpu);
        }
        finally
        {
            Marshal.WriteIntPtr(slot, _origReplace);
        }
    }

    // MSVC x64 passes the by-value TfLiteRegistration as a pointer to a caller-owned copy.
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    static int Replace(IntPtr context, IntPtr registration, IntPtr nodesToReplace, IntPtr _)
    {
        byte* fixedReg = (byte*)NativeMemory.AllocZeroed(NewRegistrationSize); // kept alive on purpose
        Buffer.MemoryCopy((void*)registration, fixedReg, NewRegistrationSize, OldRegistrationSize);
        Console.WriteLine($"  [shim] ReplaceNodeSubsetsWithDelegateKernels: custom_name='{Marshal.PtrToStringAnsi(*(IntPtr*)(fixedReg + 48))}', registration padded 64->{NewRegistrationSize}");
        var orig = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, int>)_origReplace;
        return orig(context, (IntPtr)fixedReg, nodesToReplace, _wrapper);
    }
}

static class Native
{
    const string TF = "tensorflowlite_c.dll", ET = "edgetpu.dll";
    const CallingConvention C = CallingConvention.Cdecl;

    [DllImport(ET, CallingConvention = C)] public static extern IntPtr edgetpu_version();
    [DllImport(ET, CallingConvention = C)] public static extern void edgetpu_verbosity(int v);
    [DllImport(ET, CallingConvention = C)] public static extern IntPtr edgetpu_list_devices(out nuint numDevices);
    [DllImport(ET, CallingConvention = C)] public static extern void edgetpu_free_devices(IntPtr devs);
    [DllImport(ET, CallingConvention = C, CharSet = CharSet.Ansi)] public static extern IntPtr edgetpu_create_delegate(int type, string name, IntPtr options, nuint numOptions);
    [DllImport(ET, CallingConvention = C)] public static extern void edgetpu_free_delegate(IntPtr d);

    [DllImport(TF, CallingConvention = C)] public static extern IntPtr TfLiteVersion();
    [DllImport(TF, CallingConvention = C, CharSet = CharSet.Ansi)] public static extern IntPtr TfLiteModelCreateFromFile(string path);
    [DllImport(TF, CallingConvention = C)] public static extern void TfLiteModelDelete(IntPtr m);
    [DllImport(TF, CallingConvention = C)] public static extern IntPtr TfLiteInterpreterOptionsCreate();
    [DllImport(TF, CallingConvention = C)] public static extern void TfLiteInterpreterOptionsDelete(IntPtr o);
    [DllImport(TF, CallingConvention = C)] public static extern void TfLiteInterpreterOptionsSetNumThreads(IntPtr o, int n);
    [DllImport(TF, CallingConvention = C)] public static extern void TfLiteInterpreterOptionsAddDelegate(IntPtr o, IntPtr d);
    [DllImport(TF, CallingConvention = C)] public static extern IntPtr TfLiteInterpreterCreate(IntPtr m, IntPtr o);
    [DllImport(TF, CallingConvention = C)] public static extern void TfLiteInterpreterDelete(IntPtr i);
    [DllImport(TF, CallingConvention = C)] public static extern int TfLiteInterpreterAllocateTensors(IntPtr i);
    [DllImport(TF, CallingConvention = C)] public static extern int TfLiteInterpreterInvoke(IntPtr i);
    [DllImport(TF, CallingConvention = C)] public static extern IntPtr TfLiteInterpreterGetInputTensor(IntPtr i, int idx);
    [DllImport(TF, CallingConvention = C)] public static extern int TfLiteInterpreterGetOutputTensorCount(IntPtr i);
    [DllImport(TF, CallingConvention = C)] public static extern IntPtr TfLiteInterpreterGetOutputTensor(IntPtr i, int idx);
    [DllImport(TF, CallingConvention = C)] public static extern nuint TfLiteTensorByteSize(IntPtr t);
    [DllImport(TF, CallingConvention = C)] public static extern IntPtr TfLiteTensorData(IntPtr t);
    [DllImport(TF, CallingConvention = C)] public static extern IntPtr TfLiteInterpreterGetTensor(IntPtr i, int index);
    [DllImport(TF, CallingConvention = C)] public static extern IntPtr TfLiteTensorName(IntPtr t);
    [DllImport(TF, CallingConvention = C)] public static extern int TfLiteTensorCopyFromBuffer(IntPtr t, byte[] data, nuint size);
    [DllImport(TF, CallingConvention = C)] public static extern int TfLiteTensorCopyToBuffer(IntPtr t, byte[] data, nuint size);
}
