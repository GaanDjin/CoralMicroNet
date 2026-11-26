using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace CoralMicroNet.Usb
{
    public enum DfuState : byte
    {
        AppIdle = 0, AppDetach = 1, DfuIdle = 2, DnloadSync = 3, DnBusy = 4, DnloadIdle = 5,
        ManifestSync = 6, Manifest = 7, ManifestWaitReset = 8, UploadIdle = 9, Error = 10,
    }

    public struct DfuStatus
    {
        public byte Status;        // 0 = OK
        public int PollTimeoutMs;
        public DfuState State;

        public override string ToString() => $"status={Status} state={State} poll={PollTimeoutMs}ms";
    }

    /// <summary>DFU functional descriptor (USB DFU 1.1, type 0x21) + the interface it belongs to.</summary>
    public sealed class DfuDescriptor
    {
        public byte InterfaceNumber;
        public byte Attributes;
        public int DetachTimeoutMs;
        public int TransferSize;
        public int BcdDfuVersion;

        public bool CanDownload => (Attributes & 0x1) != 0;
        public bool CanUpload => (Attributes & 0x2) != 0;
        public bool ManifestationTolerant => (Attributes & 0x4) != 0;
        public bool WillDetach => (Attributes & 0x8) != 0;

        public override string ToString() =>
            $"if={InterfaceNumber} transfer={TransferSize} detach={DetachTimeoutMs}ms dfu=0x{BcdDfuVersion:X4} " +
            $"[{(CanDownload ? "dnload " : "")}{(CanUpload ? "upload " : "")}{(ManifestationTolerant ? "manifest-tolerant " : "")}{(WillDetach ? "will-detach" : "")}]";
    }

    /// <summary>
    /// Talks to the Coral USB Accelerator. On power-up it is a bare DFU bootloader
    /// (1a6e:089a); we push the Apex firmware into RAM, verify it, port-reset, and it
    /// comes back as the ML device (18d1:9302).
    /// </summary>
    public static class CoralDfu
    {
        public const ushort DfuVid = 0x1A6E, DfuPid = 0x089A;
        public const ushort AppVid = 0x18D1, AppPid = 0x9302;

        /// <summary>DeviceInterfaceGUIDs from Google's WinUSB INFs (coral_usb_accelerator_(dfu).inf / coral_usb_accelerator.inf).</summary>
        public static readonly Guid DfuInterfaceGuid = new Guid("3413A96E-B1D1-4026-961B-6082E4DD4947");
        public static readonly Guid AppInterfaceGuid = new Guid("01152DA2-8235-43B7-A67C-28FF9BD3F8A4");

        private const byte DFU_DETACH = 0, DFU_DNLOAD = 1, DFU_UPLOAD = 2, DFU_GETSTATUS = 3, DFU_CLRSTATUS = 4, DFU_GETSTATE = 5;
        private const byte OUT_CLASS_IFACE = 0x21, IN_CLASS_IFACE = 0xA1;

        public static Action<string> Log = s => { };

        // ---------------- descriptors ----------------

        public static DfuDescriptor FindDfuDescriptor(byte[] config)
        {
            byte currentIf = 0;
            bool inDfuIf = false;
            for (int p = 0; p + 2 <= config.Length && config[p] >= 2; p += config[p])
            {
                byte len = config[p], type = config[p + 1];
                if (type == 4 && len >= 9) // interface
                {
                    currentIf = config[p + 2];
                    inDfuIf = config[p + 5] == 0xFE && config[p + 6] == 0x01; // app-specific / DFU
                }
                else if (type == 0x21 && inDfuIf && len >= 7)
                {
                    return new DfuDescriptor
                    {
                        InterfaceNumber = currentIf,
                        Attributes = config[p + 2],
                        DetachTimeoutMs = config[p + 3] | (config[p + 4] << 8),
                        TransferSize = config[p + 5] | (config[p + 6] << 8),
                        BcdDfuVersion = len >= 9 ? config[p + 7] | (config[p + 8] << 8) : 0x0100,
                    };
                }
            }
            return null;
        }

        /// <summary>Pretty-print a configuration descriptor (interfaces + endpoints).</summary>
        public static string DescribeConfig(byte[] config)
        {
            var sb = new StringBuilder();
            for (int p = 0; p + 2 <= config.Length && config[p] >= 2; p += config[p])
            {
                byte len = config[p], type = config[p + 1];
                switch (type)
                {
                    case 2:
                        sb.AppendLine($"  config: {config[p + 4]} interface(s), attrs=0x{config[p + 7]:X2}, maxpower={config[p + 8] * 2}mA");
                        break;
                    case 4:
                        sb.AppendLine($"  interface {config[p + 2]} alt {config[p + 3]}: {config[p + 4]} ep, class {config[p + 5]:X2}/{config[p + 6]:X2}/{config[p + 7]:X2}");
                        break;
                    case 5:
                        string[] kinds = { "control", "isoch", "bulk", "interrupt" };
                        byte addr = config[p + 2];
                        sb.AppendLine($"    ep 0x{addr:X2} {((addr & 0x80) != 0 ? "IN " : "OUT")} {kinds[config[p + 3] & 3],-9} maxpacket={config[p + 4] | (config[p + 5] << 8)} interval={config[p + 6]}");
                        break;
                    case 0x21:
                        sb.AppendLine($"    DFU functional: {FindDfuDescriptor(config)}");
                        break;
                    case 0x30:
                        sb.AppendLine($"    SuperSpeed companion: maxburst={config[p + 2]}");
                        break;
                    default:
                        sb.AppendLine($"  descriptor type 0x{type:X2} len {len}");
                        break;
                }
            }
            return sb.ToString();
        }

        // ---------------- DFU requests ----------------

        public static DfuStatus GetStatus(IUsbControl dev, DfuDescriptor d)
        {
            var b = dev.ControlIn(IN_CLASS_IFACE, DFU_GETSTATUS, 0, d.InterfaceNumber, 6);
            if (b.Length < 6) throw new IOException("Short DFU_GETSTATUS reply");
            return new DfuStatus { Status = b[0], PollTimeoutMs = b[1] | (b[2] << 8) | (b[3] << 16), State = (DfuState)b[4] };
        }

        public static void ClearStatus(IUsbControl dev, DfuDescriptor d) =>
            dev.ControlOut(OUT_CLASS_IFACE, DFU_CLRSTATUS, 0, d.InterfaceNumber, null, 0);

        public static DfuState GetState(IUsbControl dev, DfuDescriptor d) =>
            (DfuState)dev.ControlIn(IN_CLASS_IFACE, DFU_GETSTATE, 0, d.InterfaceNumber, 1)[0];

        /// <summary>GETSTATUS until the device leaves the busy/sync states, honouring bwPollTimeout.</summary>
        private static DfuStatus WaitWhileBusy(IUsbControl dev, DfuDescriptor d)
        {
            for (int i = 0; ; i++)
            {
                var s = GetStatus(dev, d);
                if (s.State != DfuState.DnBusy && s.State != DfuState.DnloadSync && s.State != DfuState.ManifestSync && s.State != DfuState.Manifest)
                    return s;
                if (i > 200) throw new TimeoutException("DFU device stuck in " + s.State);
                if (s.PollTimeoutMs > 0) Thread.Sleep(Math.Min(s.PollTimeoutMs, 1000));
            }
        }

        // ---------------- firmware update ----------------

        /// <summary>Downloads <paramref name="firmware"/> (DFU_DNLOAD), then reads it back (DFU_UPLOAD) to verify.</summary>
        public static void Flash(IUsbControl dev, byte[] firmware, bool verify = true)
        {
            var config = dev.GetConfigDescriptor();
            var d = FindDfuDescriptor(config) ?? throw new IOException("No DFU interface in configuration descriptor");
            Log("DFU descriptor: " + d);

            var s = GetStatus(dev, d);
            Log("initial: " + s);
            if (s.State == DfuState.Error) { ClearStatus(dev, d); s = GetStatus(dev, d); Log("after CLRSTATUS: " + s); }
            if (s.State != DfuState.DfuIdle) throw new IOException("Device not in dfuIDLE: " + s);

            // Blocks of wTransferSize, then a zero-length block to signal the end.
            ushort block = 0;
            int offset = 0;
            var chunk = new byte[d.TransferSize];
            while (true)
            {
                int n = Math.Min(d.TransferSize, firmware.Length - offset);
                Buffer.BlockCopy(firmware, offset, chunk, 0, n);
                dev.ControlOut(OUT_CLASS_IFACE, DFU_DNLOAD, block, d.InterfaceNumber, chunk, n);
                s = WaitWhileBusy(dev, d);

                if (n == 0)
                {
                    Log($"end-of-image block {block}: {s}");
                    if (s.Status != 0) throw new IOException("Manifestation failed: " + s);
                    break;
                }
                if (s.Status != 0 || s.State != DfuState.DnloadIdle)
                    throw new IOException($"Download failed at block {block} (offset {offset}): {s}");

                offset += n;
                block++;
                if (block % 8 == 0 || offset == firmware.Length) Log($"  sent {offset}/{firmware.Length} bytes");
            }

            if (!verify) return;
            if (!d.CanUpload) { Log("device can't upload; skipping verify"); return; }

            var readBack = new List<byte>(firmware.Length + d.TransferSize);
            for (ushort b = 0; ; b++)
            {
                var data = dev.ControlIn(IN_CLASS_IFACE, DFU_UPLOAD, b, d.InterfaceNumber, d.TransferSize);
                readBack.AddRange(data);
                if (data.Length < d.TransferSize) break;
                if (readBack.Count > firmware.Length + 64 * 1024) break; // sanity
            }
            Log($"read back {readBack.Count} bytes");
            if (readBack.Count < firmware.Length) throw new IOException($"Verify: only {readBack.Count} of {firmware.Length} bytes read back");
            for (int i = 0; i < firmware.Length; i++)
                if (readBack[i] != firmware[i]) throw new IOException($"Verify: mismatch at byte {i}");
            Log("verify OK");
        }

        /// <summary>
        /// Full bring-up: finds a DFU-mode dongle, flashes it, port-resets it and waits for
        /// the application-mode device. Returns its info, or the existing one if already up.
        /// </summary>
        public static UsbDeviceInfo BringUp(byte[] firmware, int waitSeconds = 25)
        {
            var app = WinUsbDevice.Enumerate(AppInterfaceGuid);
            if (app.Count > 0) { Log("already in application mode: " + app[0]); return app[0]; }

            var dfu = WinUsbDevice.Enumerate(DfuInterfaceGuid);
            if (dfu.Count == 0) throw new IOException("No Coral device found (neither DFU nor application mode)");
            var info = dfu[0];
            Log("DFU device: " + info);

            if (UsbDk.IsAvailable(out string why) && UsbDk.Find(DfuVid, DfuPid) is UsbDk.Device dk)
            {
                // libedgetpu's way: claim the bootloader while it's still a bootloader, flash it
                // through UsbDk, then reset it from inside the claim. No admin needed.
                using (var s = UsbDk.Session.Open(dk))
                {
                    Log("claimed via UsbDk: " + dk);
                    Flash(s, firmware);
                    Log("UsbDk bus reset: " + (s.Reset() ? "ok" : "failed"));
                }
            }
            else
            {
                Log($"UsbDk path unavailable ({why ?? "device not listed"}); using WinUSB");
                using (var dev = WinUsbDevice.Open(info))
                {
                    dev.SetPipeTimeout(0, 6000);
                    Flash(dev, firmware);
                }
                ResetDevice(info, DfuVid, DfuPid);
            }

            for (int i = 0; i < waitSeconds * 4; i++)
            {
                Thread.Sleep(250);
                app = WinUsbDevice.Enumerate(AppInterfaceGuid);
                if (app.Count > 0) { Log($"application-mode device appeared after {(i + 1) * 250}ms: {app[0]}"); return app[0]; }
            }
            throw new TimeoutException("Device did not come back as 18d1:9302");
        }

        /// <summary>
        /// Sends an app-mode device back to the DFU bootloader (libedgetpu's "usb_always_dfu" path):
        /// DFU_DETACH on interface 0, then a bus reset. Lets you reload firmware without a replug.
        /// </summary>
        public static UsbDeviceInfo ReturnToDfu(int waitSeconds = 10)
        {
            var app = WinUsbDevice.Enumerate(AppInterfaceGuid);
            if (app.Count == 0)
            {
                var dfu = WinUsbDevice.Enumerate(DfuInterfaceGuid);
                if (dfu.Count > 0) return dfu[0];
                throw new IOException("No Coral device found");
            }
            if (UsbDk.IsAvailable(out _) && UsbDk.Find(AppVid, AppPid) is UsbDk.Device dk)
            {
                using (var s = UsbDk.Session.Open(dk))
                {
                    Log("claimed via UsbDk: " + dk);
                    s.ControlOut(OUT_CLASS_IFACE, DFU_DETACH, 100, 0, null, 0);
                    Log("DFU_DETACH sent; UsbDk bus reset: " + (s.Reset() ? "ok" : "failed (already detached?)"));
                }
                for (int i = 0; i < waitSeconds * 4; i++)
                {
                    Thread.Sleep(250);
                    var dfu = WinUsbDevice.Enumerate(DfuInterfaceGuid);
                    if (dfu.Count > 0) { Log($"DFU-mode device appeared after {(i + 1) * 250}ms"); return dfu[0]; }
                }
                throw new TimeoutException("Device did not return to DFU mode");
            }

            using (var dev = WinUsbDevice.Open(app[0]))
                dev.ControlOut(OUT_CLASS_IFACE, DFU_DETACH, 100, 0, null, 0);
            Log("DFU_DETACH sent to app-mode device");

            // The Apex firmware detaches by itself; only reset if it's still sitting in app mode.
            for (int i = 0; i < 8; i++)
            {
                Thread.Sleep(250);
                var dfu = WinUsbDevice.Enumerate(DfuInterfaceGuid);
                if (dfu.Count > 0) { Log($"DFU-mode device appeared after {(i + 1) * 250}ms (self-detached)"); return dfu[0]; }
            }
            if (WinUsbDevice.Enumerate(AppInterfaceGuid).Count > 0) ResetDevice(app[0], AppVid, AppPid);

            for (int i = 0; i < waitSeconds * 4; i++)
            {
                Thread.Sleep(250);
                var dfu = WinUsbDevice.Enumerate(DfuInterfaceGuid);
                if (dfu.Count > 0) { Log($"DFU-mode device appeared after {(i + 1) * 250}ms"); return dfu[0]; }
            }
            throw new TimeoutException("Device did not return to DFU mode");
        }

        /// <summary>
        /// USB bus reset, which is what makes the bootloader jump to the loaded firmware.
        /// 1) UsbDk (no admin; needs the UsbDk driver from the Coral runtime install).
        /// 2) Hub port cycle (no extra driver; needs administrator rights).
        /// </summary>
        public static void ResetDevice(UsbDeviceInfo info, ushort vid, ushort pid)
        {
            string usbDkProblem;
            if (UsbDk.IsAvailable(out usbDkProblem))
            {
                // Claiming a device through UsbDk restarts its stack, which is itself a bus reset.
                // A freshly flashed bootloader then jumps to the firmware and re-enumerates with a
                // different VID/PID, so UsbDk_StartRedirect sits waiting for a device that never
                // comes back (~2 minutes) before failing. Run it in the background and watch the bus.
                Guid guid = vid == AppVid ? AppInterfaceGuid : DfuInterfaceGuid;
                bool found = true;
                string bgError = null;
                var worker = new Thread(() =>
                {
                    try { found = UsbDk.Reset(vid, pid, Log); }
                    catch (Exception ex) { bgError = ex.Message; }
                }) { IsBackground = true, Name = "UsbDk reset" };
                worker.Start();

                for (int i = 0; i < 40; i++) // up to 10 s
                {
                    if (worker.Join(250))
                    {
                        if (bgError == null && found) return;                // clean UsbDk reset
                        usbDkProblem = bgError ?? $"UsbDk does not list {vid:x4}:{pid:x4}";
                    }
                    if (!WinUsbDevice.Enumerate(guid).Exists(d => d.Path == info.Path))
                    {
                        // If the redirect call is still pending it will time out in the driver after ~2 min;
                        // it can't be cancelled (CancelSynchronousIo just waits for it), and it holds up
                        // process exit. BringUp/ReturnToDfu avoid this path by claiming the device first.
                        Log("device left the bus after UsbDk redirect: reset done" + (worker.IsAlive ? " (redirect call still pending; process exit may be delayed ~2 min)" : ""));
                        return;
                    }
                    if (!worker.IsAlive) break;
                }
                if (worker.IsAlive) usbDkProblem = "UsbDk redirect did not reset the device within 10 s";
            }
            Log($"UsbDk reset unavailable ({usbDkProblem}); falling back to hub port cycle (needs admin)");
            WinUsbDevice.CyclePort(info);
        }

        // ---------------- firmware sourcing ----------------

        public sealed class KnownFirmware
        {
            public string Name; public int Size; public string GitBlobSha1;
        }

        /// <summary>Firmware images in google-coral/libedgetpu driver/usb/, identified by git blob SHA-1.</summary>
        public static readonly KnownFirmware[] Known =
        {
            new KnownFirmware { Name = "apex_latest_single_ep.bin", Size = 10783, GitBlobSha1 = "7c387a9d11d432c61a4db73b56ebe2a4cd10696c" },
            new KnownFirmware { Name = "apex_latest_multi_ep.bin",  Size = 12117, GitBlobSha1 = "6894c34a9c16de8a5a4ac1aaff1848640c762062" },
        };

        /// <summary>git's blob hash: sha1("blob {size}\0" + content).</summary>
        public static string GitBlobSha1(byte[] data, int offset, int size)
        {
            using (var sha = SHA1.Create())
            {
                var hdr = Encoding.ASCII.GetBytes($"blob {size}\0");
                sha.TransformBlock(hdr, 0, hdr.Length, null, 0);
                sha.TransformFinalBlock(data, offset, size);
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        /// <summary>
        /// Scans a binary (e.g. edgetpu.dll, which embeds the firmware as a byte array) for a
        /// byte range whose git blob hash matches the published file. Returns null if absent.
        /// </summary>
        public static byte[] ExtractFirmware(byte[] container, KnownFirmware fw, Action<int> progress = null)
        {
            var hdr = Encoding.ASCII.GetBytes($"blob {fw.Size}\0");
            byte[] want = HexToBytes(fw.GitBlobSha1);
            using (var sha = SHA1.Create())
            {
                // Aligned offsets first (arrays in .rdata are usually aligned), then everything.
                foreach (int step in new[] { 16, 1 })
                {
                    for (int off = 0; off + fw.Size <= container.Length; off += step)
                    {
                        if (step == 1 && off % 16 == 0) continue;
                        sha.Initialize();
                        sha.TransformBlock(hdr, 0, hdr.Length, null, 0);
                        sha.TransformFinalBlock(container, off, fw.Size);
                        if (Equal(sha.Hash, want))
                        {
                            var r = new byte[fw.Size];
                            Buffer.BlockCopy(container, off, r, 0, fw.Size);
                            progress?.Invoke(-off - 1);
                            return r;
                        }
                        if ((off & 0xFFFF) == 0) progress?.Invoke(off);
                    }
                }
            }
            return null;
        }

        private static bool Equal(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static byte[] HexToBytes(string hex)
        {
            var r = new byte[hex.Length / 2];
            for (int i = 0; i < r.Length; i++) r[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return r;
        }
    }
}
