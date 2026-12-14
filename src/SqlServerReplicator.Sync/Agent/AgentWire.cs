using System.Text.Json;

namespace SqlServerReplicator.Sync.Agent;

/// <summary>Writes and reads the protocol's messages: one line of UTF-8 JSON each.</summary>
public static class AgentWire
{
    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, AgentProtocol.Json);
        if (bytes.Length > AgentProtocol.MaxMessageLength)
        {
            throw new InvalidOperationException("The message is too large to send to the Sync Agent.");
        }

        await stream.WriteAsync(bytes, cancellationToken);
        await stream.WriteAsync("\n"u8.ToArray(), cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    /// <summary>Reads one message; null when the other side closed the connection without sending one.</summary>
    public static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                if (buffer.Length == 0)
                {
                    return default;
                }

                break;
            }

            var end = Array.IndexOf(chunk, (byte)'\n', 0, read);
            buffer.Write(chunk, 0, end < 0 ? read : end);
            if (buffer.Length > AgentProtocol.MaxMessageLength)
            {
                throw new InvalidDataException("The message is too large.");
            }

            if (end >= 0)
            {
                break;
            }
        }

        try
        {
            return JsonSerializer.Deserialize<T>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), AgentProtocol.Json);
        }
        catch (JsonException ex)
        {
            // The message itself isn't quoted: it may carry passwords.
            throw new InvalidDataException($"The message isn't valid JSON for {typeof(T).Name} ({ex.Path}).", ex);
        }
    }
}
