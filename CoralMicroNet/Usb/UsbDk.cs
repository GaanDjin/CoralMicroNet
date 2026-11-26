using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CoralMicroNet.Usb
{
    /// <summary>
    /// Direct driver-level access to UsbDk (https://github.com/daynix/UsbDk), the USB filter
    /// driver installed by the Coral Windows runtime. No UsbDkHelper.dll: we speak its IOCTLs.
    ///
    /// Why: plain WinUSB can't reset a device, and the hub port-cycle IOCTL is admin-only. UsbDk
    /// lets any user claim ("redirect") a device and reset it.
    ///
    /// Protocol (UsbDk/Public.h, UsbDkHelper/*.cpp):
    ///   control device  \\.\UsbDk  (world-accessible, exclusive: open, use, close)
    ///     COUNT_DEVICES  -> ULONG
    ///     ENUM_DEVICES   -> USB_DK_DEVICE_INFO[]
    ///     ADD_REDIRECT   USB_DK_DEVICE_ID in -> ULONG64 out: a handle the driver created in *our* process
    ///   redirector handle
    ///     READ_PIPE / WRITE_PIPE  USB_DK_TRANSFER_REQUEST in, its Result.GenResult out
    ///     RESET_DEVICE            no buffers
    ///     CloseHandle             = stop redirect (device goes back to WinUSB)
    /// </summary>
    public static class UsbDk
    {
        private const string ControlDevicePath = @"\\.\UsbDk";

        // CTL_CODE(0xC350 /*USBDK_DEVICE_TYPE 50000*/, function, METHOD_BUFFERED, access)
        private const uint IOCTL_COUNT_DEVICES = 0xC3506144;   // 0x851, read
        private const uint IOCTL_ENUM_DEVICES = 0xC3506148;    // 0x852, read
        private const uint IOCTL_ADD_REDIRECT = 0xC350E150;    // 0x854, read|write
        private const uint IOCTL_RESET_DEVICE = 0xC350A550;    // 0x954, write
        private const uint IOCTL_WRITE_PIPE = 0xC350A558;      // 0x956, write
        private const uint IOCTL_READ_PIPE = 0xC350655C;       // 0x957, read

        private const int MaxDeviceIdLen = 200;

        // USB_DK_DEVICE_INFO: { WCHAR DeviceID[200]; WCHAR InstanceID[200]; ULONG64 FilterID, Port, Speed;
        //                       USB_DEVICE_DESCRIPTOR (18 bytes) } -> 842 bytes, padded to 848.
        private const int IdBytes = 2 * MaxDeviceIdLen * 2;
        private const int DescriptorOffset = IdBytes + 24;
        private const int InfoSize = 848;

        private const int ERROR_IO_PENDING = 997;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuf, int inSize, IntPtr outBuf, int outSize, out int returned, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(IntPtr h, uint code, IntPtr inBuf, int inSize, IntPtr outBuf, int outSize, out int returned, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateEvent(IntPtr attrs, bool manualReset, bool initialState, string name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetOverlappedResult(IntPtr file, IntPtr overlapped, out uint transferred, bool wait);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

        public sealed class Device
        {
            public string DeviceId, InstanceId;
            public ulong Port, Speed;   // Speed: 0 none, 1 low, 2 full, 3 high, 4 super
            public ushort Vid, Pid;
            internal byte[] RawId;      // the USB_DK_DEVICE_ID bytes, passed back to ADD_REDIRECT

            public override string ToString() => $"{Vid:x4}:{Pid:x4} {DeviceId} {InstanceId} port {Port} speed {Speed}";
        }

        private static SafeFileHandle OpenControl()
        {
            var h = CreateFile(ControlDevicePath, 0x80000000 | 0x40000000 /*GENERIC_READ|WRITE*/, 0, IntPtr.Zero, 3 /*OPEN_EXISTING*/, 0x80, IntPtr.Zero);
            if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Opening " + ControlDevicePath);
            return h;
        }

        /// <summary>True if the UsbDk driver is installed and its control device can be opened.</summary>
        public static bool IsAvailable(out string why)
        {
            try
            {
                using (OpenControl()) { }
                why = null;
                return true;
            }
            catch (Win32Exception e)
            {
                why = e.NativeErrorCode == 2 ? "UsbDk driver not installed" : e.Message;
                return false;
            }
        }

        public static List<Device> List()
        {
            var r = new List<Device>();
            using (var ctl = OpenControl())
            {
                IntPtr countBuf = Marshal.AllocHGlobal(4);
                try
                {
                    for (int attempt = 0; attempt < 5; attempt++)
                    {
                        if (!DeviceIoControl(ctl, IOCTL_COUNT_DEVICES, IntPtr.Zero, 0, countBuf, 4, out _, IntPtr.Zero))
                            throw new Win32Exception(Marshal.GetLastWin32Error(), "UsbDk COUNT_DEVICES");
                        int count = Marshal.ReadInt32(countBuf);
                        if (count == 0) return r;

                        IntPtr list = Marshal.AllocHGlobal(count * InfoSize);
                        try
                        {
                            if (!DeviceIoControl(ctl, IOCTL_ENUM_DEVICES, IntPtr.Zero, 0, list, count * InfoSize, out int got, IntPtr.Zero))
                                continue; // list grew between COUNT and ENUM: try again
                            for (int i = 0; i < got / InfoSize; i++)
                            {
                                IntPtr p = list + i * InfoSize;
                                var raw = new byte[IdBytes];
                                Marshal.Copy(p, raw, 0, IdBytes);
                                r.Add(new Device
                                {
                                    DeviceId = Marshal.PtrToStringUni(p),
                                    InstanceId = Marshal.PtrToStringUni(p + MaxDeviceIdLen * 2),
                                    Port = (ulong)Marshal.ReadInt64(p, IdBytes + 8),
                                    Speed = (ulong)Marshal.ReadInt64(p, IdBytes + 16),
                                    Vid = (ushort)Marshal.ReadInt16(p, DescriptorOffset + 8),
                                    Pid = (ushort)Marshal.ReadInt16(p, DescriptorOffset + 10),
                                    RawId = raw,
                                });
                            }
                            return r;
                        }
                        finally { Marshal.FreeHGlobal(list); }
                    }
                }
                finally { Marshal.FreeHGlobal(countBuf); }
            }
            throw new InvalidOperationException("UsbDk ENUM_DEVICES kept failing");
        }

        public static Device Find(ushort vid, ushort pid) => List().Find(d => d.Vid == vid && d.Pid == pid);

        /// <summary>ADD_REDIRECT: the driver re-attaches the device under itself and hands us a handle to it.</summary>
        private static IntPtr AddRedirect(Device d)
        {
            using (var ctl = OpenControl())
            {
                IntPtr id = Marshal.AllocHGlobal(IdBytes);
                IntPtr outBuf = Marshal.AllocHGlobal(8);
                try
                {
                    Marshal.Copy(d.RawId, 0, id, IdBytes);
                    if (!DeviceIoControl(ctl, IOCTL_ADD_REDIRECT, id, IdBytes, outBuf, 8, out int got, IntPtr.Zero) || got != 8)
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "UsbDk ADD_REDIRECT for " + d);
                    return new IntPtr(Marshal.ReadInt64(outBuf));
                }
                finally
                {
                    Marshal.FreeHGlobal(outBuf);
                    Marshal.FreeHGlobal(id);
                }
            }
        }

        /// <summary>
        /// A device claimed ("redirected") through UsbDk: WinUSB lets go of it and we talk to it
        /// directly. Claim a device *before* it changes identity (DFU download, detach): claiming
        /// restarts its stack, and a device that comes back as a different VID/PID leaves
        /// ADD_REDIRECT waiting about 2 minutes, in a call that can't be cancelled.
        /// </summary>
        public sealed class Session : IUsbControl, IDisposable
        {
            private IntPtr _h;
            public Device Device { get; }

            // USB_DK_TRANSFER_REQUEST (72 bytes): EndpointAddress, Buffer, BufferLength, TransferType,
            // IsoPacketsArraySize, IsoPacketsArray, Result{ BytesTransferred, UsbdStatus, IsoResultsArray }
            private const int ReqSize = 72, ReqResult = 48, ReqBytesTransferred = 48, ReqUsbdStatus = 56;

            private Session(Device d, IntPtr h)
            {
                Device = d;
                _h = h;
            }

            public static Session Open(Device d) => new Session(d, AddRedirect(d));

            /// <summary>DeviceIoControl on the redirector handle, waiting if the driver completes it asynchronously.</summary>
            private void Ioctl(uint code, IntPtr inBuf, int inSize, IntPtr outBuf, int outSize, string what)
            {
                IntPtr ov = Marshal.AllocHGlobal(32);  // OVERLAPPED (x64)
                IntPtr ev = CreateEvent(IntPtr.Zero, true, false, null);
                try
                {
                    for (int i = 0; i < 32; i += 8) Marshal.WriteInt64(ov, i, 0);
                    Marshal.WriteIntPtr(ov, 24, ev);
                    if (!DeviceIoControl(_h, code, inBuf, inSize, outBuf, outSize, out _, ov))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != ERROR_IO_PENDING) throw new Win32Exception(err, "UsbDk " + what);
                        if (!GetOverlappedResult(_h, ov, out _, true))
                            throw new Win32Exception(Marshal.GetLastWin32Error(), "UsbDk " + what);
                    }
                }
                finally
                {
                    CloseHandle(ev);
                    Marshal.FreeHGlobal(ov);
                }
            }

            /// <summary>One control transfer. Returns the data stage bytes transferred.</summary>
            private int Control(byte requestType, byte request, ushort value, ushort index, byte[] data, int length)
            {
                bool isIn = (requestType & 0x80) != 0;
                IntPtr buf = Marshal.AllocHGlobal(8 + Math.Max(length, 1));
                IntPtr req = Marshal.AllocHGlobal(ReqSize);
                try
                {
                    var setup = new byte[8];
                    setup[0] = requestType; setup[1] = request;
                    setup[2] = (byte)value; setup[3] = (byte)(value >> 8);
                    setup[4] = (byte)index; setup[5] = (byte)(index >> 8);
                    setup[6] = (byte)length; setup[7] = (byte)(length >> 8);
                    Marshal.Copy(setup, 0, buf, 8);
                    if (!isIn && length > 0) Marshal.Copy(data, 0, buf + 8, length);

                    for (int i = 0; i < ReqSize; i += 8) Marshal.WriteInt64(req, i, 0);
                    Marshal.WriteInt64(req, 8, buf.ToInt64());   // Buffer (setup packet + data stage)
                    Marshal.WriteInt64(req, 16, 8 + length);     // BufferLength
                    Marshal.WriteInt64(req, 24, 0);              // ControlTransferType

                    Ioctl(isIn ? IOCTL_READ_PIPE : IOCTL_WRITE_PIPE, req, ReqSize, req + ReqResult, 16, $"control transfer req=0x{request:X2}");

                    long status = Marshal.ReadInt64(req, ReqUsbdStatus);
                    int n = (int)Marshal.ReadInt64(req, ReqBytesTransferred);
                    if (status != 0) throw new InvalidOperationException($"UsbDk control transfer req=0x{request:X2}: USBD status 0x{status:X8}");
                    if (isIn && n > 0) Marshal.Copy(buf + 8, data, 0, Math.Min(n, length));
                    return n;
                }
                finally
                {
                    Marshal.FreeHGlobal(req);
                    Marshal.FreeHGlobal(buf);
                }
            }

            public int ControlOut(byte requestType, byte request, ushort value, ushort index, byte[] data, int length) =>
                Control(requestType, request, value, index, data, length);

            public byte[] ControlIn(byte requestType, byte request, ushort value, ushort index, int length)
            {
                var b = new byte[length];
                int n = Control(requestType, request, value, index, b, length);
                if (n < length) Array.Resize(ref b, n);
                return b;
            }

            public byte[] GetConfigDescriptor()
            {
                var head = ControlIn(0x80, 6, 0x0200, 0, 9);
                return ControlIn(0x80, 6, 0x0200, 0, head[2] | (head[3] << 8));
            }

            /// <summary>USB bus reset of the claimed device.</summary>
            public bool Reset()
            {
                try { Ioctl(IOCTL_RESET_DEVICE, IntPtr.Zero, 0, IntPtr.Zero, 0, "RESET_DEVICE"); return true; }
                catch (Win32Exception) { return false; }
            }

            /// <summary>Closing the redirector handle ends the redirect; the device goes back to WinUSB.</summary>
            public void Dispose()
            {
                if (_h != IntPtr.Zero) { CloseHandle(_h); _h = IntPtr.Zero; }
            }
        }

        /// <summary>Claims a device, issues a USB bus reset, and releases it.</summary>
        public static void Reset(Device d)
        {
            using (var s = Session.Open(d))
            {
                if (!s.Reset()) throw new InvalidOperationException("UsbDk RESET_DEVICE failed for " + d);
            }
        }

        /// <summary>Resets the first device with this VID/PID. Returns false if UsbDk doesn't see one.</summary>
        public static bool Reset(ushort vid, ushort pid, Action<string> log = null)
        {
            var d = Find(vid, pid);
            if (d == null) return false;
            log?.Invoke("UsbDk reset: " + d);
            Reset(d);
            return true;
        }
    }
}
