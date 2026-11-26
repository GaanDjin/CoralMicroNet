using System;
using System.IO;
using CoralMicroNet.Usb;

namespace CoralMicroNet
{
    /// <summary>One-call entry point: finds the dongle, loads firmware if needed, opens the chip.</summary>
    public static class CoralUsbAccelerator
    {
        /// <summary>
        /// Opens the first Coral USB Accelerator. If it's still in DFU mode, it gets firmware: from
        /// <paramref name="firmwarePath"/> if given, otherwise the copy built into this library.
        /// </summary>
        public static EdgeTpuDriver Open(string firmwarePath = null, Action<string> log = null)
        {
            if (log != null) CoralDfu.Log = log;

            if (WinUsbDevice.Enumerate(CoralDfu.AppInterfaceGuid).Count == 0)
            {
                if (WinUsbDevice.Enumerate(CoralDfu.DfuInterfaceGuid).Count == 0)
                    throw new IOException("No Coral USB Accelerator found");
                CoralDfu.BringUp(LoadFirmware(firmwarePath));
            }

            var drv = new EdgeTpuDriver(ApexUsbDevice.OpenFirst());
            if (log != null) drv.Log = log;
            drv.Open();
            return drv;
        }

        private const string EmbeddedFirmware = "CoralMicroNet.Firmware.apex_latest_single_ep.bin";

        /// <summary>
        /// Firmware image for the USB bootloader, in order of preference:
        /// 1. <paramref name="firmwarePath"/>, if given (e.g. a newer image);
        /// 2. the copy embedded in this assembly (libedgetpu's apex_latest_single_ep.bin);
        /// 3. extracted from an installed edgetpu.dll, as a last resort.
        /// Built-in images are checked against the git hash of the published file.
        /// </summary>
        public static byte[] LoadFirmware(string firmwarePath = null)
        {
            if (firmwarePath != null) { CoralDfu.Log("firmware: " + firmwarePath); return File.ReadAllBytes(firmwarePath); }

            var known = CoralDfu.Known[0];
            using (var s = typeof(CoralUsbAccelerator).Assembly.GetManifestResourceStream(EmbeddedFirmware))
            {
                if (s != null)
                {
                    var fw = new byte[s.Length];
                    int read = 0;
                    while (read < fw.Length) read += s.Read(fw, read, fw.Length - read);
                    if (fw.Length == known.Size && CoralDfu.GitBlobSha1(fw, 0, fw.Length) == known.GitBlobSha1)
                    { CoralDfu.Log($"firmware: embedded {EmbeddedFirmware} ({fw.Length} bytes, hash verified)"); return fw; }
                }
            }

            string dll = Path.Combine(Environment.SystemDirectory, "edgetpu.dll");
            if (File.Exists(dll))
            {
                var fw = CoralDfu.ExtractFirmware(File.ReadAllBytes(dll), known);
                if (fw != null) { CoralDfu.Log("firmware: extracted from " + dll); return fw; }
            }
            throw new FileNotFoundException("No firmware available: pass the path to apex_latest_single_ep.bin");
        }
    }
}
