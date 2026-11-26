namespace CoralMicroNet.Usb
{
    /// <summary>
    /// Register sequences recorded from libedgetpu (edgetpu.dll, RuntimeVersion 14) at verbosity 10,
    /// opening a freshly-flashed Coral USB Accelerator and closing it again.
    /// Each entry: (write?, width, address, value). For reads, value is what the official driver saw.
    ///
    /// The 0x1Axxx block is the USB bridge's SCU/clock/power control; 0x4xxxx is the TPU core
    /// (inaccessible until 0x1A30C/0x1A318 have powered it up; touching it earlier stalls the pipe).
    /// Names are not known yet, so these stay as a replayable script for now.
    /// </summary>
    internal static class ApexChipScripts
    {
        public static readonly (bool write, int width, uint address, ulong value)[] Open =
        {
            // --- power / clock up (bridge SCU) ---
            (false, 32, 0x1A30C, 0xF0059),
            (true, 32, 0x1A30C, 0xF0059),
            (false, 32, 0x1A314, 0x110000),
            (false, 32, 0x1A318, 0x50C5025C),
            (false, 32, 0x1A318, 0x50C5025C),
            (true, 32, 0x1A318, 0x5085025C),
            (false, 32, 0x1A318, 0x50850004),   // hardware clears bits 0x258: wait for it
            // --- TPU core now reachable ---
            (false, 64, 0x44018, 0x0),
            (true, 64, 0x4A000, 0x1),
            (true, 64, 0x48788, 0x7F),
            (false, 64, 0x48788, 0x7F),
            (true, 64, 0x40020, 0x1E02),
            (false, 32, 0x1A314, 0x110000),
            (true, 32, 0x1A314, 0x150000),
            (false, 32, 0x1A000, 0x219089A),
            // --- "InitializeChip: enabling only sc host interrupt descriptors" ---
            (true, 64, 0x4C148, 0xF0),
            (true, 64, 0x4C160, 0x0),
            (true, 64, 0x4C058, 0x80),
            (true, 64, 0x44018, 0x1),
            (true, 64, 0x44158, 0x1),
            (true, 64, 0x44198, 0x1),
            (true, 64, 0x441D8, 0x1),
            (true, 64, 0x44218, 0x1),
            (true, 64, 0x48788, 0x7F),
            (false, 64, 0x48788, 0x7F),
            (true, 64, 0x400C0, 0x1),
            (true, 64, 0x40150, 0x1),
            (true, 64, 0x40110, 0x1),
            (true, 64, 0x40250, 0x1),
            (true, 64, 0x40298, 0x1),
            (true, 64, 0x402E0, 0x1),
            (true, 64, 0x40328, 0x1),
            (true, 64, 0x40190, 0x1),
            (true, 64, 0x401D0, 0x1),
            (true, 64, 0x40210, 0x1),
            (true, 64, 0x4C060, 0x1),
            (true, 64, 0x4C070, 0x1),
            (true, 64, 0x4C080, 0x1),
            (true, 64, 0x4C090, 0x1),
            (true, 64, 0x4C0A0, 0x1),
            (false, 32, 0x1A0D4, 0x1),
            (true, 32, 0x1A0D4, 0x80000001),
            (false, 32, 0x1A704, 0x70007F),
            (true, 32, 0x1A704, 0x7F),
            (false, 32, 0x1A33C, 0xC003F),
            (true, 32, 0x1A33C, 0x3F),
            (true, 32, 0x1A500, 0x1),
            (true, 32, 0x1A600, 0x1),
            (true, 32, 0x1A558, 0x3),
            (true, 32, 0x1A658, 0x3),
            (false, 32, 0x1A0D8, 0x0),
            (true, 32, 0x1A0D8, 0x80000000),
        };

        public static readonly (bool write, int width, uint address, ulong value)[] Close =
        {
            (true, 64, 0x4C070, 0x0),
            (true, 64, 0x4C080, 0x0),
            (true, 64, 0x4C090, 0x0),
            (true, 64, 0x4C0A0, 0x0),
            (false, 32, 0x1A0D4, 0x80000001),
            (true, 32, 0x1A0D4, 0x1),
            (false, 32, 0x1A704, 0x7F),
            (true, 32, 0x1A704, 0x70007F),
            (false, 32, 0x1A33C, 0x3F),
            (true, 32, 0x1A33C, 0xC003F),
            (true, 32, 0x1A500, 0x0),
            (true, 32, 0x1A600, 0x0),
            (true, 32, 0x1A558, 0x0),
            (true, 32, 0x1A658, 0x0),
            (false, 32, 0x1A0D8, 0x80000000),
            (true, 32, 0x1A0D8, 0x0),
            (true, 64, 0x4C060, 0x0),
            (true, 64, 0x44018, 0x2),
            (true, 64, 0x44158, 0x2),
            (true, 64, 0x44198, 0x2),
            (true, 64, 0x441D8, 0x2),
            (true, 64, 0x44218, 0x2),
            (true, 64, 0x48788, 0x7F),
            (false, 64, 0x48788, 0x7F),
            (true, 64, 0x400C0, 0x2),
            (true, 64, 0x40150, 0x2),
            (true, 64, 0x40110, 0x2),
            (true, 64, 0x40250, 0x2),
            (true, 64, 0x40298, 0x2),
            (true, 64, 0x402E0, 0x2),
            (true, 64, 0x40328, 0x2),
            (true, 64, 0x40190, 0x2),
            (true, 64, 0x401D0, 0x2),
            (true, 64, 0x40210, 0x2),
            (false, 32, 0x1A318, 0x5085000C),
            (true, 32, 0x1A318, 0x50C5000C),
            (false, 32, 0x1A318, 0x50C5025C),
            (true, 32, 0x1907C, 0xF),
            (true, 32, 0x1907C, 0x0),
        };
    }
}
