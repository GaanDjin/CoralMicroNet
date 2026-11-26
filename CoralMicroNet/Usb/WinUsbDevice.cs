using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static CoralMicroNet.Usb.WinUsbNative;

namespace CoralMicroNet.Usb
{
    /// <summary>A present device exposing a given WinUSB device-interface GUID.</summary>
    public sealed class UsbDeviceInfo
    {
        public string Path;        // \\?\usb#vid_xxxx&pid_xxxx#...#{guid}
        public int DevInst;        // CfgMgr devnode (for finding the parent hub)
        public int PortNumber;     // port on the parent hub (SPDRP_ADDRESS)

        public override string ToString() => $"{Path} (port {PortNumber})";
    }

    public enum UsbSpeed { Unknown = 0, Low = 1, Full = 2, High = 3 }

    /// <summary>
    /// Thin wrapper over winusb.dll: control transfers, bulk/interrupt pipes,
    /// descriptors, plus a hub port-cycle (the only way to "reset" a WinUSB device).
    /// </summary>
    public sealed class WinUsbDevice : IUsbControl, IDisposable
    {
        private SafeFileHandle _file;
        private IntPtr _winusb;
        public UsbDeviceInfo Info { get; }

        private WinUsbDevice(UsbDeviceInfo info, SafeFileHandle file, IntPtr winusb)
        {
            Info = info;
            _file = file;
            _winusb = winusb;
        }

        public static List<UsbDeviceInfo> Enumerate(Guid interfaceGuid)
        {
            var result = new List<UsbDeviceInfo>();
            IntPtr set = SetupDiGetClassDevs(ref interfaceGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == new IntPtr(-1)) throw new Win32Exception();
            try
            {
                for (int i = 0; ; i++)
                {
                    var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                    if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref interfaceGuid, i, ref ifData)) break;

                    var devInfo = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                    SetupDiGetDeviceInterfaceDetail(set, ref ifData, IntPtr.Zero, 0, out int size, ref devInfo);
                    IntPtr detail = Marshal.AllocHGlobal(size);
                    try
                    {
                        // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize: 8 on x64, 6 on x86.
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(set, ref ifData, detail, size, out _, ref devInfo))
                            throw new Win32Exception();
                        var info = new UsbDeviceInfo
                        {
                            Path = Marshal.PtrToStringUni(detail + 4),
                            DevInst = devInfo.DevInst,
                        };
                        var buf = new byte[4];
                        if (SetupDiGetDeviceRegistryProperty(set, ref devInfo, SPDRP_ADDRESS, out _, buf, 4, out _))
                            info.PortNumber = BitConverter.ToInt32(buf, 0);
                        result.Add(info);
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return result;
        }

        public static WinUsbDevice Open(UsbDeviceInfo info)
        {
            var file = CreateFile(info.Path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (file.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateFile failed for " + info.Path);
            if (!WinUsb_Initialize(file, out IntPtr h))
            {
                int err = Marshal.GetLastWin32Error();
                file.Dispose();
                throw new Win32Exception(err, "WinUsb_Initialize failed");
            }
            return new WinUsbDevice(info, file, h);
        }

        // ---------------- control ----------------

        /// <summary>Host-to-device control transfer. Returns bytes sent.</summary>
        public int ControlOut(byte requestType, byte request, ushort value, ushort index, byte[] data, int length)
        {
            var setup = new WINUSB_SETUP_PACKET { RequestType = requestType, Request = request, Value = value, Index = index, Length = (ushort)length };
            if (!WinUsb_ControlTransfer(_winusb, setup, length == 0 ? null : data, (uint)length, out uint n, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"ControlOut req=0x{request:X2} val={value} failed");
            return (int)n;
        }

        /// <summary>Device-to-host control transfer. Returns the bytes received.</summary>
        public byte[] ControlIn(byte requestType, byte request, ushort value, ushort index, int length)
        {
            var buf = new byte[length];
            var setup = new WINUSB_SETUP_PACKET { RequestType = requestType, Request = request, Value = value, Index = index, Length = (ushort)length };
            if (!WinUsb_ControlTransfer(_winusb, setup, buf, (uint)length, out uint n, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"ControlIn req=0x{request:X2} val={value} failed");
            if (n != length) Array.Resize(ref buf, (int)n);
            return buf;
        }

        public byte[] GetDescriptor(byte type, byte index = 0, int maxLength = 512)
        {
            var buf = new byte[maxLength];
            if (!WinUsb_GetDescriptor(_winusb, type, index, 0, buf, (uint)maxLength, out uint n))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"GetDescriptor type {type} failed");
            Array.Resize(ref buf, (int)n);
            return buf;
        }

        public byte[] GetDeviceDescriptor() => GetDescriptor(1, 0, 18);

        public byte[] GetConfigDescriptor()
        {
            var head = GetDescriptor(2, 0, 9);
            int total = head[2] | (head[3] << 8);
            return GetDescriptor(2, 0, total);
        }

        public UsbSpeed Speed
        {
            get
            {
                uint len = 1;
                var b = new byte[1];
                return WinUsb_QueryDeviceInformation(_winusb, DEVICE_SPEED, ref len, b) ? (UsbSpeed)b[0] : UsbSpeed.Unknown;
            }
        }

        // ---------------- pipes ----------------

        public void SetPipeTimeout(byte pipeId, uint milliseconds)
        {
            if (!WinUsb_SetPipePolicy(_winusb, pipeId, PIPE_TRANSFER_TIMEOUT, 4, ref milliseconds))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"SetPipePolicy timeout on 0x{pipeId:X2} failed");
        }

        public int WritePipe(byte pipeId, byte[] data, int length)
        {
            if (!WinUsb_WritePipe(_winusb, pipeId, data, (uint)length, out uint n, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"WritePipe 0x{pipeId:X2} failed");
            return (int)n;
        }

        public int ReadPipe(byte pipeId, byte[] buffer, int length)
        {
            if (!WinUsb_ReadPipe(_winusb, pipeId, buffer, (uint)length, out uint n, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"ReadPipe 0x{pipeId:X2} failed");
            return (int)n;
        }

        // ---------------- reset ----------------

        private static readonly Guid GUID_DEVINTERFACE_USB_HUB = new Guid("f18a0e88-c30c-11d0-8815-00a0c906bed8");
        private const uint IOCTL_USB_HUB_CYCLE_PORT = 0x220444; // CTL_CODE(FILE_DEVICE_USB, 273, METHOD_BUFFERED, FILE_ANY_ACCESS)

        /// <summary>
        /// Electrically re-enumerates the device by asking its parent hub to cycle the port.
        /// The device stays powered, so RAM-loaded firmware survives. Close any handle first.
        /// </summary>
        public static void CyclePort(UsbDeviceInfo info)
        {
            if (CM_Get_Parent(out int hub, info.DevInst, 0) != CR_SUCCESS)
                throw new InvalidOperationException("CM_Get_Parent failed");
            var id = new StringBuilder(512);
            if (CM_Get_Device_ID(hub, id, id.Capacity, 0) != CR_SUCCESS)
                throw new InvalidOperationException("CM_Get_Device_ID failed");

            Guid g = GUID_DEVINTERFACE_USB_HUB;
            if (CM_Get_Device_Interface_List_Size(out int len, ref g, id.ToString(), 0) != CR_SUCCESS || len <= 1)
                throw new InvalidOperationException("Parent hub " + id + " exposes no hub interface");
            var chars = new char[len];
            if (CM_Get_Device_Interface_List(ref g, id.ToString(), chars, len, 0) != CR_SUCCESS)
                throw new InvalidOperationException("CM_Get_Device_Interface_List failed");
            string hubPath = new string(chars).Split('\0')[0];

            using (var h = CreateFile(hubPath, GENERIC_WRITE, FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Opening hub " + hubPath + " failed");
                // USB_CYCLE_PORT_PARAMS { ULONG ConnectionIndex; ULONG StatusReturned; }
                var p = new byte[8];
                BitConverter.GetBytes(info.PortNumber).CopyTo(p, 0);
                if (!DeviceIoControl(h, IOCTL_USB_HUB_CYCLE_PORT, p, 8, p, 8, out _, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, $"IOCTL_USB_HUB_CYCLE_PORT on port {info.PortNumber} failed: " +
                        $"win32 error {err} ({new Win32Exception(err).Message}), USBD status 0x{BitConverter.ToUInt32(p, 4):X8}, hub {hubPath}");
                }
            }
        }

        public void Dispose()
        {
            if (_winusb != IntPtr.Zero) { WinUsb_Free(_winusb); _winusb = IntPtr.Zero; }
            _file?.Dispose();
            _file = null;
        }
    }
}
