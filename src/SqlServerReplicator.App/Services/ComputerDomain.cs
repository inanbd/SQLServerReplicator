using System.Runtime.InteropServices;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// The Windows domain this computer belongs to. The Sync Agent runs as the system account, which other servers
/// see as the computer's domain account (DOMAIN\COMPUTER$), and only when the computer is in a domain.
/// The user's own domain can differ, and on a computer in a workgroup it's just the computer's name.
/// </summary>
internal static class ComputerDomain
{
    private const int NetSetupDomainName = 3;

    /// <summary>The domain's short (NetBIOS) name; null in a workgroup, or when Windows can't say.</summary>
    public static string? Name { get; } = Read();

    private static string? Read()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            if (NetGetJoinInformation(null, out var name, out var status) != 0)
            {
                return null;
            }

            try
            {
                return status == NetSetupDomainName ? Marshal.PtrToStringUni(name) : null;
            }
            finally
            {
                NetApiBufferFree(name);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetJoinInformation(string? server, out IntPtr name, out int status);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
