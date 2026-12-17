using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace PrintFlow.Infrastructure.Printing;

internal sealed class PrinterHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public PrinterHandle() : base(true) { }
    protected override bool ReleaseHandle() => WinSpool.ClosePrinter(handle);
}
internal static class WinSpool
{
    private const string Lib = "winspool.drv";
    internal static PrinterHandle Open(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!OpenPrinterW(name, out var handle, 0))
            throw new Win32Exception();
        return handle;
    }
    internal delegate bool Read(nint ptr, int size, out int needed);
    internal static T Query<T>(Read read, Func<nint, T> parse)
    {
        int size = 0;
        for (int i = 0; i < 4; i++)
        {
            var ptr = size == 0 ? 0 : Marshal.AllocHGlobal(size);
            try
            {
                if (read(ptr, size, out int needed))
                    return parse(ptr);
                int error = Marshal.GetLastPInvokeError();
                if (error != 122 || needed <= size)
                    throw new Win32Exception(error);
                size = needed;
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }
        throw new IOException("Spooler buffer changed during read.");
    }
    [DllImport(Lib, CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool OpenPrinterW(string name, out PrinterHandle handle, nint defaults);
    [DllImport(Lib)] internal static extern bool ClosePrinter(nint handle);
    [DllImport(Lib, ExactSpelling = true, SetLastError = true)]
    internal static extern bool GetPrinterW(PrinterHandle handle, int level, nint buffer, int size, out int needed);
    [DllImport(Lib, ExactSpelling = true, SetLastError = true)]
    internal static extern bool EnumJobsW(PrinterHandle handle, uint start, uint count, int level, nint data, int size, out int needed, out int returned);
    [DllImport(Lib, ExactSpelling = true, SetLastError = true)]
    internal static extern bool SetPrinterW(PrinterHandle handle, int level, ref nint devMode, int command);
    [DllImport(Lib, ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern int DocumentPropertiesW(nint owner, PrinterHandle handle, string name, nint output, nint input, int flags);
}
