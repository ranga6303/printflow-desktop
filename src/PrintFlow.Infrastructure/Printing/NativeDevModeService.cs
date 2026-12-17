using System.ComponentModel;
using System.Printing.Interop;
using System.Runtime.InteropServices;
using static PrintFlow.Infrastructure.Printing.WinSpool;
namespace PrintFlow.Infrastructure.Printing;

public sealed class NativeDevModeService : IDevModeService
{
    private const int DM_OUT_BUFFER = 2, DM_IN_PROMPT = 4, DM_IN_BUFFER = 8, PerUser = 9;
    private static byte[]? ReadUser(PrinterHandle handle) => Query((nint ptr, int size, out int need) =>
    GetPrinterW(handle, PerUser, ptr, size, out need), ptr =>
    {
        if (ptr == 0 || Marshal.ReadIntPtr(ptr) == 0)
            return null;
        var mode = Marshal.ReadIntPtr(ptr);
        int length = (ushort)Marshal.ReadInt16(mode, 68) + (ushort)Marshal.ReadInt16(mode, 70);
        var bytes = new byte[length];
        Marshal.Copy(mode, bytes, 0, length);
        return bytes;
    });
    public PreferenceResult Show(string printer, nint owner)
    {
        if (owner == 0)
            throw new ArgumentException("Window owner required.");
        using var handle = Open(printer);
        int size = DocumentPropertiesW(owner, handle, printer, 0, 0, 0);
        if (size < 220)
            throw new InvalidDataException("Invalid driver DEVMODE.");
        nint mode = Marshal.AllocHGlobal(size);
        try
        {
            if (DocumentPropertiesW(owner, handle, printer, mode, 0, DM_OUT_BUFFER) != 1)
                throw new InvalidOperationException("Cannot read driver defaults.");
            var user = ReadUser(handle);
            if (user != null)
            {
                if (user.Length < 220 || user.Length > size)
                    throw new InvalidDataException("Incompatible user settings.");
                Marshal.Copy(user, 0, mode, user.Length);
            }
            int result = DocumentPropertiesW(owner, handle, printer, mode, mode, DM_IN_BUFFER | DM_OUT_BUFFER | DM_IN_PROMPT);
            if (result == 2)
                return new(false, "Cancelled. Preferences unchanged.", null);
            if (result != 1)
                throw new InvalidOperationException("Driver dialog failed.");
            using var converter = new PrintTicketConverter(printer, 1);
            var expected = new byte[size];
            Marshal.Copy(mode, expected, 0, size);
            var selected = TicketSettings.Read(converter.ConvertDevModeToPrintTicket(expected));
            var info9 = mode;
            if (!SetPrinterW(handle, PerUser, ref info9, 0))
                throw new Win32Exception();
            var bytes = ReadUser(handle) ?? throw new IOException("Write accepted but read-back failed.");
            var actual = TicketSettings.Read(converter.ConvertDevModeToPrintTicket(bytes));
            return new(true, selected == actual && actual != new OperatorOverrides() ? "Per-user settings verified." : "Check the read-back values for differences.", actual);
        }
        finally { Marshal.FreeHGlobal(mode); }
    }
}
