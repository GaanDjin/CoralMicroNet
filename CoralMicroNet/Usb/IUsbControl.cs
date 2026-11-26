namespace CoralMicroNet.Usb
{
    /// <summary>Control-pipe access, implemented over WinUSB and over UsbDk.</summary>
    public interface IUsbControl
    {
        int ControlOut(byte requestType, byte request, ushort value, ushort index, byte[] data, int length);
        byte[] ControlIn(byte requestType, byte request, ushort value, ushort index, int length);
        byte[] GetConfigDescriptor();
    }
}
