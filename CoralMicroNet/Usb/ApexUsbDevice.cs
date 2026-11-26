using System;
using System.IO;

namespace CoralMicroNet.Usb
{
    /// <summary>Tags carried in bulk-out headers and event descriptors (libedgetpu DescriptorTag).</summary>
    public enum ApexTag : byte
    {
        Instructions = 0, InputActivations = 1, Parameters = 2, OutputActivations = 3,
        Interrupt0 = 4, Interrupt1 = 5, Interrupt2 = 6, Interrupt3 = 7,
    }

    /// <summary>16-byte packet from the event endpoint (0x82): "a DMA of this kind finished / is wanted".</summary>
    public struct ApexEvent
    {
        public ulong Offset;
        public uint Length;
        public ApexTag Tag;

        public override string ToString() => $"{Tag} offset=0x{Offset:X} length={Length}";
    }

    /// <summary>
    /// The Coral USB Accelerator in application mode (18d1:9302), driven over WinUSB.
    ///
    /// Wire protocol (from libedgetpu usb_ml_commands.cc):
    ///   CSR read : bmRequestType 0xC0, bRequest 1 (32-bit) / 0 (64-bit), wValue = addr &amp; 0xFFFF, wIndex = addr &gt;&gt; 16
    ///   CSR write: bmRequestType 0x40, same bRequest/wValue/wIndex, little-endian value as data
    ///   Bulk OUT 0x01: 8-byte header [u32 length][u8 tag &amp; 0xF][3 bytes pad] then the payload
    ///   Bulk IN 0x81: output activations; IN 0x82: 16-byte events; INTR IN 0x83: 4-byte interrupts
    /// </summary>
    public sealed class ApexUsbDevice : IDisposable
    {
        public const byte BulkOut = 0x01, BulkIn = 0x81, EventIn = 0x82, InterruptIn = 0x83;

        private const byte VendorIn = 0xC0, VendorOut = 0x40;
        private const byte Req64 = 0, Req32 = 1;

        public WinUsbDevice Usb { get; }

        /// <summary>Optional trace hook, e.g. to print every register access.</summary>
        public Action<string> Trace;

        public ApexUsbDevice(WinUsbDevice usb)
        {
            Usb = usb;
        }

        /// <summary>Opens the first application-mode device (run CoralDfu.BringUp first).</summary>
        public static ApexUsbDevice OpenFirst()
        {
            var list = WinUsbDevice.Enumerate(CoralDfu.AppInterfaceGuid);
            if (list.Count == 0) throw new IOException("No Coral device in application mode (18d1:9302)");
            return new ApexUsbDevice(WinUsbDevice.Open(list[0]));
        }

        // ---------------- CSRs ----------------

        public uint ReadRegister32(uint address)
        {
            var b = Usb.ControlIn(VendorIn, Req32, (ushort)address, (ushort)(address >> 16), 4);
            if (b.Length != 4) throw new IOException($"ReadRegister32 0x{address:X}: got {b.Length} bytes");
            uint v = BitConverter.ToUInt32(b, 0);
            Trace?.Invoke($"ReadRegister32 [0x{address:X}] == 0x{v:X}");
            return v;
        }

        public ulong ReadRegister64(uint address)
        {
            var b = Usb.ControlIn(VendorIn, Req64, (ushort)address, (ushort)(address >> 16), 8);
            if (b.Length != 8) throw new IOException($"ReadRegister64 0x{address:X}: got {b.Length} bytes");
            ulong v = BitConverter.ToUInt64(b, 0);
            Trace?.Invoke($"ReadRegister64 [0x{address:X}] == 0x{v:X}");
            return v;
        }

        public void WriteRegister32(uint address, uint value)
        {
            Trace?.Invoke($"WriteRegister32 [0x{address:X}] := 0x{value:X}");
            Usb.ControlOut(VendorOut, Req32, (ushort)address, (ushort)(address >> 16), BitConverter.GetBytes(value), 4);
        }

        public void WriteRegister64(uint address, ulong value)
        {
            Trace?.Invoke($"WriteRegister64 [0x{address:X}] := 0x{value:X}");
            Usb.ControlOut(VendorOut, Req64, (ushort)address, (ushort)(address >> 16), BitConverter.GetBytes(value), 8);
        }

        // ---------------- bulk ----------------

        /// <summary>Sends a header + payload on the single bulk-out endpoint, in chunks.</summary>
        public void Send(ApexTag tag, byte[] data, int offset, int length, int chunkSize = 1024 * 1024)
        {
            var header = new byte[8];
            BitConverter.GetBytes((uint)length).CopyTo(header, 0);
            header[4] = (byte)((byte)tag & 0xF);
            Trace?.Invoke($"bulk out header {BitConverter.ToString(header)} ({tag}, {length} bytes)");
            Usb.WritePipe(BulkOut, header, 8);

            var chunk = new byte[Math.Min(chunkSize, Math.Max(length, 1))];
            for (int sent = 0; sent < length;)
            {
                int n = Math.Min(chunk.Length, length - sent);
                Buffer.BlockCopy(data, offset + sent, chunk, 0, n);
                int w = Usb.WritePipe(BulkOut, chunk, n);
                if (w != n) throw new IOException($"Short bulk write: {w} of {n}");
                sent += n;
            }
        }

        public ApexEvent ReadEvent()
        {
            var b = new byte[16];
            int n = Usb.ReadPipe(EventIn, b, 16);
            if (n != 16) throw new IOException($"Short event read: {n} bytes");
            var e = new ApexEvent { Offset = BitConverter.ToUInt64(b, 0), Length = BitConverter.ToUInt32(b, 8), Tag = (ApexTag)(b[12] & 0xF) };
            Trace?.Invoke("event " + e);
            return e;
        }

        public uint ReadInterrupt()
        {
            var b = new byte[4];
            int n = Usb.ReadPipe(InterruptIn, b, 4);
            if (n != 4) throw new IOException($"Short interrupt read: {n} bytes");
            uint v = BitConverter.ToUInt32(b, 0);
            Trace?.Invoke($"interrupt 0x{v:X8}");
            return v;
        }

        /// <summary>Reads up to <paramref name="length"/> bytes of output activations.</summary>
        public int ReadOutput(byte[] buffer, int length) => Usb.ReadPipe(BulkIn, buffer, length);

        public void Dispose() => Usb.Dispose();
    }
}
