using System.Runtime.InteropServices;

namespace BrimDeck.Native;

// How many processor packages (sockets) the machine has: GetLogicalProcessorInformationEx returns one record per package
// (RelationProcessorPackage). The sensor service reads the registers of the package its thread runs on, so with more than one its
// processor power is one package's, not the processor's (PowerProvider.Sample). One where Windows does not say.
internal static class ProcessorPackages
{
    private const int RelationProcessorPackage = 3;
    public static int Count { get; } = Read();

    private static int Read()
    {
        uint length = 0;
        GetLogicalProcessorInformationEx(RelationProcessorPackage, IntPtr.Zero, ref length);
        if (length == 0 || length > int.MaxValue) return 1;
        var buffer = Marshal.AllocHGlobal((int)length);
        try
        {
            if (!GetLogicalProcessorInformationEx(RelationProcessorPackage, buffer, ref length)) return 1;
            int count = 0;
            // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX: Relationship (4 bytes), Size (4 bytes), then that relationship's structure.
            for (int at = 0, size; at + 8 <= (int)length; at += size)
            {
                size = Marshal.ReadInt32(buffer, at + 4);
                if (size < 8) break;
                count++;
            }
            return count > 0 ? count : 1;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref uint length);
}
