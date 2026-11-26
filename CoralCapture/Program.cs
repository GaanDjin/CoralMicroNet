// CoralCapture: turn a USBPcap capture (.pcapng from Wireshark/dumpcap, or .pcap from
// USBPcapCMD) of the Coral USB Accelerator into a readable transaction trace.
//
//   CoralCapture <capture.pcapng> [--device N] [--dissect <dir>] [--all]
//
//   --device N    only this USB device address (default: auto-detect Coral by VID)
//   --dissect D   a CoralDissect --dump folder; bulk-out payloads are compared against
//                 its bitstream*.bin / parameters.bin to reveal what gets patched
//   --all         print every packet (default collapses runs of bulk-in reads)

using System.Text;

if (args.Length == 0) { Console.WriteLine("usage: CoralCapture <capture.pcapng> [--device N] [--dissect <dir>] [--all]"); return 1; }
string Arg(string n) { int i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

var packets = Pcap.Read(args[0]);
Console.WriteLine($"{packets.Count} USBPcap records");

// ---------- pick the Coral device(s) ----------
var coral = new HashSet<int>();
if (Arg("--device") is string d) coral.Add(int.Parse(d));
else
{
    foreach (var p in packets)
    {
        // GET_DESCRIPTOR(device) completion: 18 bytes, bDescriptorType 1.
        if (p.Transfer == 2 && p.FromDevice && p.Data.Length >= 18 && p.Data[0] == 18 && p.Data[1] == 1)
        {
            int vid = p.Data[8] | p.Data[9] << 8, pid = p.Data[10] | p.Data[11] << 8;
            if ((vid == 0x1A6E && pid == 0x089A) || (vid == 0x18D1 && pid == 0x9302))
            {
                if (coral.Add(p.Device)) Console.WriteLine($"device address {p.Device} = {vid:x4}:{pid:x4} ({(vid == 0x18D1 ? "app mode" : "DFU mode")})");
            }
        }
    }
    if (coral.Count == 0)
    {
        Console.WriteLine("No Coral device descriptor seen (start the capture before plugging in). Devices in capture:");
        foreach (var g in packets.GroupBy(p => p.Device).OrderBy(g => g.Key))
            Console.WriteLine($"  address {g.Key}: {g.Count()} records, endpoints {string.Join(",", g.Select(p => $"0x{p.Endpoint:X2}").Distinct())}");
        Console.WriteLine("Re-run with --device N.");
        return 1;
    }
}

// ---------- reference blobs for patch detection ----------
var refs = new List<(string name, byte[] data)>();
if (Arg("--dissect") is string dir)
{
    foreach (var f in Directory.GetFiles(dir, "*.bin", SearchOption.AllDirectories))
        refs.Add((Path.GetRelativePath(dir, f), File.ReadAllBytes(f)));
    Console.WriteLine($"loaded {refs.Count} reference blobs from {dir}");
}

bool all = args.Contains("--all");
double t0 = packets.Count > 0 ? packets[0].Time : 0;
var pendingCtrl = new Dictionary<ulong, (Rec setup, byte[] outData)>();

// Bulk-out stream reassembly: an 8-byte header announces (length, tag), payload follows in chunks.
int streamRemaining = 0; byte streamTag = 0; MemoryStream stream = null; double streamStart = 0;
string[] tagNames = { "instructions", "input", "parameters", "output", "irq0", "irq1", "irq2", "irq3" };

// Collapse consecutive bulk-in completions on the same endpoint.
byte runEp = 0; int runCount = 0, runBytes = 0; double runStart = 0; byte[] runFirst = null;
void FlushRun()
{
    if (runCount == 0) return;
    Console.WriteLine($"{runStart - t0,10:F6}  BULK IN  ep 0x{runEp:X2}  {runCount} reads, {runBytes} bytes total  first: {Hex(runFirst, 16)}");
    runCount = 0; runBytes = 0;
}

foreach (var p in packets.Where(p => coral.Contains(p.Device)))
{
    double t = p.Time - t0;
    string dev = coral.Count > 1 ? $"[{p.Device}] " : "";

    if (p.Transfer == 2) // control
    {
        FlushRun();
        if (!p.FromDevice && p.Stage == 0 && p.Data.Length >= 8)
        {
            pendingCtrl[p.IrpId] = (p, p.Data.Length > 8 ? p.Data[8..] : null);
        }
        else if (!p.FromDevice && p.Stage == 1 && pendingCtrl.TryGetValue(p.IrpId, out var pc))
        {
            pendingCtrl[p.IrpId] = (pc.setup, p.Data);
        }
        else if (p.FromDevice && pendingCtrl.TryGetValue(p.IrpId, out var done))
        {
            pendingCtrl.Remove(p.IrpId);
            var s = done.setup.Data;
            byte bmRT = s[0], bReq = s[1];
            int wValue = s[2] | s[3] << 8, wIndex = s[4] | s[5] << 8, wLength = s[6] | s[7] << 8;
            bool isIn = (bmRT & 0x80) != 0;
            byte[] data = isIn ? p.Data : done.outData ?? Array.Empty<byte>();
            string status = p.Status == 0 ? "" : $"  STATUS 0x{p.Status:X8}";
            Console.WriteLine($"{t,10:F6}  {dev}CTRL {(isIn ? "IN " : "OUT")} bmRT=0x{bmRT:X2} bReq=0x{bReq:X2} wValue=0x{wValue:X4} wIndex=0x{wIndex:X4} wLen={wLength,-4} {Describe(bmRT, bReq, wValue, wIndex, data)}{status}");
        }
        continue;
    }

    if (p.Transfer == 3 && !p.FromDevice && (p.Endpoint & 0x80) == 0) // bulk OUT submit
    {
        FlushRun();
        if (streamRemaining == 0 && p.Data.Length == 8)
        {
            int len = (int)BitConverter.ToUInt32(p.Data, 0);
            streamTag = p.Data[4];
            streamRemaining = len;
            stream = new MemoryStream(len);
            streamStart = t;
            Console.WriteLine($"{t,10:F6}  {dev}BULK OUT ep 0x{p.Endpoint:X2}  HEADER {Hex(p.Data, 8)}  -> {len} bytes of {(streamTag < tagNames.Length ? tagNames[streamTag] : "tag " + streamTag)}");
            continue;
        }
        if (streamRemaining > 0)
        {
            stream.Write(p.Data);
            streamRemaining -= p.Data.Length;
            if (all) Console.WriteLine($"{t,10:F6}  {dev}BULK OUT ep 0x{p.Endpoint:X2}  chunk {p.Data.Length} bytes");
            if (streamRemaining <= 0)
            {
                var payload = stream.ToArray();
                Console.WriteLine($"{t,10:F6}  {dev}BULK OUT ep 0x{p.Endpoint:X2}  payload complete: {payload.Length} bytes in {(t - streamStart) * 1000:F1} ms ({payload.Length / Math.Max(t - streamStart, 1e-6) / 1e6:F1} MB/s)  first: {Hex(payload, 16)}");
                CompareToRefs(payload);
                streamRemaining = 0;
            }
            continue;
        }
        Console.WriteLine($"{t,10:F6}  {dev}BULK OUT ep 0x{p.Endpoint:X2}  {p.Data.Length} bytes (no header)  {Hex(p.Data, 16)}");
        continue;
    }

    if ((p.Transfer == 3 || p.Transfer == 1) && p.FromDevice && (p.Endpoint & 0x80) != 0) // bulk/interrupt IN completion
    {
        if (p.Data.Length == 0 && p.Status != 0) continue; // cancelled reads at shutdown
        string kind = p.Transfer == 1 ? "INTR IN" : "BULK IN";
        if (p.Endpoint == 0x81 && !all)
        {
            if (runCount > 0 && runEp != p.Endpoint) FlushRun();
            if (runCount == 0) { runEp = p.Endpoint; runStart = t; runFirst = p.Data; }
            runCount++; runBytes += p.Data.Length;
            continue;
        }
        FlushRun();
        string extra = "";
        if (p.Endpoint == 0x82 && p.Data.Length >= 16)
        {
            // EventDescriptor guess: u64 address/offset, u32 length, u8 tag (verify against log)
            extra = $"  (u64 {BitConverter.ToUInt64(p.Data, 0):X}, u32 {BitConverter.ToUInt32(p.Data, 8)}, tag? {p.Data[12]})";
        }
        Console.WriteLine($"{t,10:F6}  {dev}{kind,-8} ep 0x{p.Endpoint:X2}  {p.Data.Length,5} bytes  {Hex(p.Data, 32)}{extra}{(p.Status != 0 ? $"  STATUS 0x{p.Status:X8}" : "")}");
    }
}
FlushRun();
return 0;

void CompareToRefs(byte[] payload)
{
    foreach (var (name, data) in refs)
    {
        if (data.Length != payload.Length) continue;
        var diffs = new List<int>();
        for (int i = 0; i < data.Length; i++) if (data[i] != payload[i]) diffs.Add(i);
        if (diffs.Count == 0) { Console.WriteLine($"              == identical to {name}"); return; }
        if (diffs.Count < data.Length / 4)
        {
            Console.WriteLine($"              == {name} with {diffs.Count} bytes changed:");
            foreach (var i in diffs.Take(40))
                Console.WriteLine($"                 byte {i,8} (bit {i * 8,9}): {data[i]:X2} -> {payload[i]:X2}");
            if (diffs.Count > 40) Console.WriteLine($"                 ... {diffs.Count - 40} more");
            return;
        }
    }
    if (refs.Count > 0) Console.WriteLine("              (no matching reference blob)");
}

static string Hex(byte[] b, int max) =>
    b == null ? "" : string.Join(" ", b.Take(max).Select(x => x.ToString("x2"))) + (b.Length > max ? " …" : "");

static string Describe(byte bmRT, byte bReq, int wValue, int wIndex, byte[] data)
{
    int type = (bmRT >> 5) & 3; // 0 std, 1 class, 2 vendor
    if (type == 0)
    {
        string[] std = { "GET_STATUS", "CLEAR_FEATURE", "?", "SET_FEATURE", "?", "SET_ADDRESS", "GET_DESCRIPTOR", "SET_DESCRIPTOR", "GET_CONFIGURATION", "SET_CONFIGURATION", "GET_INTERFACE", "SET_INTERFACE" };
        string name = bReq < std.Length ? std[bReq] : $"std 0x{bReq:X2}";
        if (bReq == 6) name += $"({wValue >> 8}:{wValue & 0xFF})";
        return $"{name}  {Hex(data, 24)}";
    }
    if (type == 1)
    {
        string[] dfu = { "DFU_DETACH", "DFU_DNLOAD", "DFU_UPLOAD", "DFU_GETSTATUS", "DFU_CLRSTATUS", "DFU_GETSTATE", "DFU_ABORT" };
        string name = bReq < dfu.Length ? dfu[bReq] : $"class 0x{bReq:X2}";
        return $"{name}  {(data.Length > 24 ? $"[{data.Length} bytes] " : "")}{Hex(data, 24)}";
    }
    // Vendor request = CSR access: bReq 1 -> 32-bit, 0 -> 64-bit; address = wIndex<<16 | wValue.
    uint addr = (uint)((wIndex << 16) | wValue);
    string val = data.Length == 4 ? $"0x{BitConverter.ToUInt32(data, 0):X}" : data.Length == 8 ? $"0x{BitConverter.ToUInt64(data, 0):X}" : Hex(data, 24);
    string width = bReq == 1 ? "32" : bReq == 0 ? "64" : $"?{bReq}";
    return (bmRT & 0x80) != 0 ? $"ReadRegister{width} [0x{addr:X}] == {val}" : $"WriteRegister{width} [0x{addr:X}] := {val}";
}

/// <summary>One USBPcap record.</summary>
sealed class Rec
{
    public double Time;
    public ulong IrpId;
    public uint Status;
    public ushort Function;
    public bool FromDevice;    // info bit 0: PDO -> FDO (completion)
    public int Bus, Device;
    public byte Endpoint;
    public byte Transfer;      // 0 iso, 1 interrupt, 2 control, 3 bulk
    public byte Stage;         // control only: 0 setup, 1 data, 2 status, 3 complete
    public byte[] Data;
}

static class Pcap
{
    const int LINKTYPE_USBPCAP = 249;

    public static List<Rec> Read(string path)
    {
        var b = File.ReadAllBytes(path);
        uint magic = BitConverter.ToUInt32(b, 0);
        return magic == 0x0A0D0D0A ? ReadPcapNg(b) : ReadPcap(b, magic);
    }

    static List<Rec> ReadPcap(byte[] b, uint magic)
    {
        bool nano = magic == 0xA1B23C4D;
        if (magic != 0xA1B2C3D4 && !nano) throw new InvalidDataException("Not pcap/pcapng (or big-endian, unsupported)");
        int linkType = BitConverter.ToInt32(b, 20);
        if (linkType != LINKTYPE_USBPCAP) throw new InvalidDataException($"Link type {linkType}, expected USBPcap (249)");
        var list = new List<Rec>();
        for (int p = 24; p + 16 <= b.Length;)
        {
            uint sec = BitConverter.ToUInt32(b, p), frac = BitConverter.ToUInt32(b, p + 4);
            int incl = BitConverter.ToInt32(b, p + 8);
            var r = Parse(b, p + 16, incl, sec + frac / (nano ? 1e9 : 1e6));
            if (r != null) list.Add(r);
            p += 16 + incl;
        }
        return list;
    }

    static List<Rec> ReadPcapNg(byte[] b)
    {
        var list = new List<Rec>();
        var ifLink = new List<int>();
        var ifRes = new List<double>();
        for (int p = 0; p + 12 <= b.Length;)
        {
            uint type = BitConverter.ToUInt32(b, p);
            int len = BitConverter.ToInt32(b, p + 4);
            if (len < 12) break;
            if (type == 1) // Interface Description Block
            {
                ifLink.Add(BitConverter.ToUInt16(b, p + 8));
                double res = 1e-6;
                for (int o = p + 16; o + 4 <= p + len - 4;)
                {
                    int code = BitConverter.ToUInt16(b, o), olen = BitConverter.ToUInt16(b, o + 2);
                    if (code == 0) break;
                    if (code == 9 && olen >= 1)
                    {
                        byte v = b[o + 4];
                        res = (v & 0x80) != 0 ? Math.Pow(2, -(v & 0x7F)) : Math.Pow(10, -v);
                    }
                    o += 4 + ((olen + 3) & ~3);
                }
                ifRes.Add(res);
            }
            else if (type == 6) // Enhanced Packet Block
            {
                int ifId = BitConverter.ToInt32(b, p + 8);
                ulong ts = ((ulong)BitConverter.ToUInt32(b, p + 12) << 32) | BitConverter.ToUInt32(b, p + 16);
                int caplen = BitConverter.ToInt32(b, p + 20);
                if (ifId < ifLink.Count && ifLink[ifId] == LINKTYPE_USBPCAP)
                {
                    var r = Parse(b, p + 28, caplen, ts * ifRes[ifId]);
                    if (r != null) list.Add(r);
                }
            }
            p += len;
        }
        return list;
    }

    // USBPCAP_BUFFER_PACKET_HEADER (packed): headerLen u16, irpId u64, status u32, function u16,
    // info u8, bus u16, device u16, endpoint u8, transfer u8, dataLength u32 [, stage u8 for control]
    static Rec Parse(byte[] b, int p, int caplen, double time)
    {
        if (caplen < 27) return null;
        int hdr = BitConverter.ToUInt16(b, p);
        var r = new Rec
        {
            Time = time,
            IrpId = BitConverter.ToUInt64(b, p + 2),
            Status = BitConverter.ToUInt32(b, p + 10),
            Function = BitConverter.ToUInt16(b, p + 14),
            FromDevice = (b[p + 16] & 1) != 0,
            Bus = BitConverter.ToUInt16(b, p + 17),
            Device = BitConverter.ToUInt16(b, p + 19),
            Endpoint = b[p + 21],
            Transfer = b[p + 22],
        };
        int dataLen = BitConverter.ToInt32(b, p + 23);
        if (r.Transfer == 2 && hdr >= 28) r.Stage = b[p + 27];
        int avail = Math.Max(0, Math.Min(dataLen, caplen - hdr));
        r.Data = new byte[avail];
        Buffer.BlockCopy(b, p + hdr, r.Data, 0, avail);
        return r;
    }
}
