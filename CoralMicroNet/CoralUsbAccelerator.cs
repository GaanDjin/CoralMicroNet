using System;
using System.IO;
using CoralMicroNet.Usb;

namespace CoralMicroNet
{
    /// <summary>One-call entry point: finds the dongle, loads firmware if needed, opens the chip.</summary>
    public static class CoralUsbAccelerator
    {
        /// <summary>
        /// Opens the first Coral USB Accelerator. If it's still in DFU mode, firmware is loaded from
        /// <paramref name="firmwarePath"/>, or else pulled out of an installed edgetpu.dll.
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

        public static byte[] LoadFirmware(string firmwarePath = null)
        {
            if (firmwarePath != null) return File.ReadAllBytes(firmwarePath);

            string dll = Path.Combine(Environment.SystemDirectory, "edgetpu.dll");
            if (File.Exists(dll))
            {
                var fw = CoralDfu.ExtractFirmware(File.ReadAllBytes(dll), CoralDfu.Known[0]);
                if (fw != null) return fw;
            }
            throw new FileNotFoundException("No firmware: pass apex_latest_single_ep.bin, or install the Edge TPU runtime (edgetpu.dll) to extract it from");
        }
    }
}
