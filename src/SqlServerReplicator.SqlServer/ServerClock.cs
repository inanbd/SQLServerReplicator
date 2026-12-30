using Microsoft.Data.SqlClient;

namespace SqlServerReplicator.SqlServer;

/// <summary>
/// Gives the times replication records their place in the world. SQL Server writes them with GETDATE(): the server's own
/// clock, without a time zone. A server in another zone than this computer would otherwise seem hours early or late.
/// </summary>
internal sealed class ServerClock
{
    /// <summary>
    /// CURRENT_TIMEZONE_ID came with SQL Server 2022; for older versions Windows has the same name in the registry.
    /// Someone who may read neither still gets the offset of this moment, which is right except for times from
    /// before the last change to or from daylight saving time.
    /// </summary>
    internal const string ReadSql =
        """
        DECLARE @zone nvarchar(128);
        BEGIN TRY
            EXEC sys.sp_executesql N'SELECT @zone = CURRENT_TIMEZONE_ID();', N'@zone nvarchar(128) OUTPUT', @zone OUTPUT;
        END TRY
        BEGIN CATCH
            SET @zone = NULL;
        END CATCH;
        IF @zone IS NULL
        BEGIN TRY
            EXEC master.dbo.xp_regread N'HKEY_LOCAL_MACHINE', N'SYSTEM\CurrentControlSet\Control\TimeZoneInformation', N'TimeZoneKeyName', @zone OUTPUT, N'no_output';
        END TRY
        BEGIN CATCH
            SET @zone = NULL;
        END CATCH;
        SELECT @zone, SYSDATETIMEOFFSET();
        """;

    private readonly DateTimeOffset _now;
    private readonly TimeZoneInfo? _zone;

    internal ServerClock(DateTimeOffset now, string? zoneId)
    {
        _now = now;

        // Windows pads the registry value with whatever was there before, after a null character.
        var id = zoneId?.Split('\0')[0].Trim();
        if (!string.IsNullOrEmpty(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) && zone.GetUtcOffset(now) == now.Offset)
        {
            _zone = zone;
        }
    }

    public static async Task<ServerClock> ReadAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(ReadSql, connection) { CommandTimeout = 30 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new ServerClock(reader.GetDateTimeOffset(1), reader.IsDBNull(0) ? null : reader.GetString(0));
    }

    /// <summary>The moment at which the server's clock showed this time.</summary>
    public DateTimeOffset? At(DateTime? serverTime)
    {
        if (serverTime is not { } value)
        {
            return null;
        }

        var time = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
        if (_zone is null)
        {
            return new DateTimeOffset(time, _now.Offset);
        }

        if (_zone.IsAmbiguousTime(time))
        {
            // The hour the clock goes through twice in autumn. The later one, unless that is still to come: what the
            // server recorded has already happened. (A minute of grace, because the time may be newer than "now".)
            var moments = _zone.GetAmbiguousTimeOffsets(time).Select(offset => new DateTimeOffset(time, offset)).OrderDescending().ToList();
            return moments.Where(m => m <= _now.AddMinutes(1)).Append(moments[^1]).First();
        }

        return new DateTimeOffset(time, _zone.GetUtcOffset(time));
    }
}
