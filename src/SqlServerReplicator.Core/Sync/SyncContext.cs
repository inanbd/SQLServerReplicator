namespace SqlServerReplicator.Core.Sync;

/// <summary>
/// The Change Tracking context the engine writes with. SQL Server stores it with each change, so the
/// engine can tell its own writes from everyone else's: changes it copied to a member are not copied
/// back, and changes a member sent to the source go on to the other members but not back to it.
/// </summary>
public static class SyncContext
{
    // "SR", a direction byte, then the group and member IDs: 35 bytes, within the 128 SQL Server allows.
    private const byte Marker1 = (byte)'S';
    private const byte Marker2 = (byte)'R';

    /// <summary>Written at a member when changes from the source are applied there.</summary>
    public static byte[] FromSource(Guid groupId, Guid memberId) => Build((byte)'D', groupId, memberId);

    /// <summary>Written at the source when changes from a member are applied there.</summary>
    public static byte[] FromMember(Guid groupId, Guid memberId) => Build((byte)'U', groupId, memberId);

    private static byte[] Build(byte direction, Guid groupId, Guid memberId)
    {
        var bytes = new byte[35];
        bytes[0] = Marker1;
        bytes[1] = Marker2;
        bytes[2] = direction;
        groupId.TryWriteBytes(bytes.AsSpan(3, 16));
        memberId.TryWriteBytes(bytes.AsSpan(19, 16));
        return bytes;
    }
}
