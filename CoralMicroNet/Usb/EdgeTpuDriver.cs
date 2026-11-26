using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using CoralMicroNet.Formats;

namespace CoralMicroNet.Usb
{
    /// <summary>
    /// Runs compiled DarwiNN executables on a Coral USB Accelerator with nothing but WinUSB:
    /// replay the chip open script, patch buffer addresses into the instruction bitstreams,
    /// then walk the executable's DMA hints (send instructions / inputs / parameters, read
    /// outputs, wait for the scalar-core interrupt).
    /// </summary>
    public sealed class EdgeTpuDriver : IDisposable
    {
        public ApexUsbDevice Device { get; }
        public Action<string> Log = s => { };

        private ulong _cachedParameterToken;
        private bool _open;

        // Fake "device addresses". Over USB the driver uses host pointers as addresses; the chip only
        // needs them to be distinct, so we hand out page-aligned values in separate windows.
        private const ulong ParamBase = 0x0000_0201_0000_0000;
        private const ulong ScratchBase = 0x0000_0202_0000_0000;
        private const ulong InputBase = 0x0000_0203_0000_0000;
        private const ulong OutputBase = 0x0000_0204_0000_0000;

        public EdgeTpuDriver(ApexUsbDevice device)
        {
            Device = device;
        }

        // ---------------- chip open / close ----------------

        public void Open()
        {
            Device.Usb.SetPipeTimeout(0, 6000);
            Device.Usb.SetPipeTimeout(ApexUsbDevice.BulkIn, 6000);
            Device.Usb.SetPipeTimeout(ApexUsbDevice.EventIn, 6000);
            RunScript(ApexChipScripts.Open, "open");
            _open = true;
            _cachedParameterToken = 0;
        }

        public void Close()
        {
            if (!_open) return;
            RunScript(ApexChipScripts.Close, "close");
            _open = false;
        }

        private void RunScript((bool write, int width, uint address, ulong value)[] script, string name)
        {
            int mismatches = 0;
            foreach (var (write, width, address, value) in script)
            {
                if (write)
                {
                    if (width == 32) Device.WriteRegister32(address, (uint)value);
                    else Device.WriteRegister64(address, value);
                    continue;
                }
                // Reads double as "wait until": poll briefly for the value the official driver saw.
                ulong got = 0;
                for (int i = 0; i < 50; i++)
                {
                    got = width == 32 ? Device.ReadRegister32(address) : Device.ReadRegister64(address);
                    if (got == value) break;
                    Thread.Sleep(2);
                }
                if (got != value)
                {
                    mismatches++;
                    Log($"  {name}: read 0x{address:X} = 0x{got:X}, official driver saw 0x{value:X}");
                }
            }
            Log($"{name} script: {script.Length} accesses, {mismatches} read mismatches");
        }

        // ---------------- instruction linking ----------------

        /// <summary>Writes a 32-bit value into a bitstream at an arbitrary bit offset, LSB first.</summary>
        public static void PatchBits(byte[] bits, int bitOffset, uint value)
        {
            for (int i = 0; i < 32; i++)
            {
                int bit = bitOffset + i;
                int byteIdx = bit >> 3, shift = bit & 7;
                if (((value >> i) & 1) != 0) bits[byteIdx] |= (byte)(1 << shift);
                else bits[byteIdx] &= (byte)~(1 << shift);
            }
        }

        public static uint ReadBits(byte[] bits, int bitOffset)
        {
            uint v = 0;
            for (int i = 0; i < 32; i++)
            {
                int bit = bitOffset + i;
                if ((bits[bit >> 3] & (1 << (bit & 7))) != 0) v |= 1u << i;
            }
            return v;
        }

        private ulong AddressFor(DarwinnExecutable exe, FieldMeta meta)
        {
            switch (meta.Desc)
            {
                case FieldDescription.BaseAddressParameter: return ParamBase;
                case FieldDescription.BaseAddressScratch: return ScratchBase;
                case FieldDescription.BaseAddressInputActivation:
                    return InputBase + (ulong)IndexOf(exe.InputLayers, meta.Name) * 0x1000_0000;
                case FieldDescription.BaseAddressOutputActivation:
                    return OutputBase + (ulong)IndexOf(exe.OutputLayers, meta.Name) * 0x1000_0000;
                default: throw new InvalidDataException("Unknown field " + meta.Desc);
            }
        }

        private static int IndexOf(List<DarwinnLayer> layers, string name)
        {
            int i = layers.FindIndex(l => l.Name == name);
            return i < 0 ? 0 : i;
        }

        /// <summary>Copies each bitstream and patches every base-address field.</summary>
        public byte[][] Link(DarwinnExecutable exe)
        {
            var linked = new byte[exe.Bitstreams.Count][];
            for (int b = 0; b < exe.Bitstreams.Count; b++)
            {
                var bs = exe.Bitstreams[b];
                var copy = (byte[])bs.Bitstream.Clone();
                foreach (var fo in bs.FieldOffsets)
                {
                    ulong addr = AddressFor(exe, fo.Meta);
                    uint half = fo.Meta.Position == FieldPosition.Upper32Bit ? (uint)(addr >> 32) : (uint)addr;
                    uint before = ReadBits(copy, fo.OffsetBit);
                    PatchBits(copy, fo.OffsetBit, half);
                    Log($"  link bitstream{b} bit {fo.OffsetBit}: {fo.Meta.Desc} {fo.Meta.Name ?? ""} {fo.Meta.Position} 0x{before:X8} -> 0x{half:X8}");
                }
                linked[b] = copy;
            }
            return linked;
        }

        // ---------------- execution ----------------

        /// <summary>
        /// Executes one DarwiNN executable by following its DMA hints.
        /// inputs/outputs are keyed by layer name; outputs come back raw (device layout).
        /// </summary>
        public Dictionary<string, byte[]> Execute(DarwinnExecutable exe, byte[] parameters, Dictionary<string, byte[]> inputs)
        {
            if (!exe.DmaFullyDeterministic)
                throw new NotSupportedException("Executable needs non-deterministic DMA handling (event-driven); not implemented yet");

            var bitstreams = Link(exe);
            var outputs = exe.OutputLayers.ToDictionary(l => l.Name, l => new byte[l.SizeBytes]);

            foreach (var h in exe.DmaHints)
            {
                switch (h.Kind)
                {
                    case DmaHintKind.Instruction:
                    {
                        var bs = bitstreams[h.InstructionChunkIndex];
                        Log($"  -> instructions chunk {h.InstructionChunkIndex}: {bs.Length} bytes");
                        Device.Send(ApexTag.Instructions, bs, 0, bs.Length);
                        break;
                    }
                    case DmaHintKind.Descriptor when h.Direction == DmaDirection.Infeed:
                    {
                        if (h.Meta.Desc == FieldDescription.BaseAddressParameter)
                        {
                            Log($"  -> parameters [{h.OffsetInBytes}..+{h.SizeInBytes}]");
                            Device.Send(ApexTag.Parameters, parameters, h.OffsetInBytes, h.SizeInBytes);
                        }
                        else if (h.Meta.Desc == FieldDescription.BaseAddressInputActivation)
                        {
                            if (!inputs.TryGetValue(h.Meta.Name, out var data))
                                throw new ArgumentException($"Missing input '{h.Meta.Name}'");
                            Log($"  -> input '{h.Meta.Name}' [{h.OffsetInBytes}..+{h.SizeInBytes}]");
                            Device.Send(ApexTag.InputActivations, data, h.OffsetInBytes, h.SizeInBytes);
                        }
                        else throw new NotSupportedException("Infeed of " + h.Meta.Desc);
                        break;
                    }
                    case DmaHintKind.Descriptor when h.Direction == DmaDirection.Outfeed:
                    {
                        var dst = outputs[h.Meta.Name];
                        int got = 0;
                        var chunk = new byte[h.SizeInBytes];
                        while (got < h.SizeInBytes)
                        {
                            int n = Device.ReadOutput(chunk, h.SizeInBytes - got);
                            if (n == 0) throw new IOException($"Zero-length read on output '{h.Meta.Name}' after {got} bytes");
                            Buffer.BlockCopy(chunk, 0, dst, h.OffsetInBytes + got, n);
                            got += n;
                        }
                        Log($"  <- output '{h.Meta.Name}' [{h.OffsetInBytes}..+{got}]");
                        break;
                    }
                    case DmaHintKind.Interrupt:
                    {
                        while (true)
                        {
                            var e = Device.ReadEvent();
                            Log($"  <- event {e}");
                            if (e.Tag >= ApexTag.Interrupt0) break;
                        }
                        break;
                    }
                    case DmaHintKind.Fence:
                        break;
                }
            }
            return outputs;
        }

        /// <summary>
        /// Runs a package: does parameter caching once (if the package has a caching executable),
        /// then the inference executable. Returns raw device-layout outputs by layer name.
        /// </summary>
        public Dictionary<string, byte[]> Infer(DarwinnPackage pkg, Dictionary<string, byte[]> inputs)
        {
            var run = pkg.Executables.FirstOrDefault(e => e.Type == ExecutableType.ExecutionOnly)
                   ?? pkg.Executables.First(e => e.Type == ExecutableType.StandAlone);

            if (run.Type == ExecutableType.ExecutionOnly && _cachedParameterToken != run.ParameterCachingToken)
            {
                var cache = pkg.Executables.First(e => e.Type == ExecutableType.ParameterCaching && e.ParameterCachingToken == run.ParameterCachingToken);
                Log($"parameter caching: {cache.Parameters.Length:N0} bytes");
                Execute(cache, cache.Parameters, new Dictionary<string, byte[]>());
                _cachedParameterToken = run.ParameterCachingToken;
            }
            Log("inference");
            return Execute(run, run.Parameters, inputs);
        }

        public void Dispose()
        {
            try { Close(); } catch { }
            Device.Dispose();
        }
    }
}
