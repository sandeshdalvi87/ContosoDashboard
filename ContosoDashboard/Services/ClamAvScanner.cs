using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace ContosoDashboard.Services;

/// <summary>
/// Bounded ClamAV daemon adapter. It accepts only a loopback IP address and treats every
/// unexpected reply, connection failure, protocol limit, or timeout as an error verdict.
/// </summary>
public sealed class ClamAvScanner : IMalwareScanner
{
    private const int ChunkSize = 64 * 1024;
    private const int MaximumReplyBytes = 4096;
    private readonly IPAddress _address;
    private readonly int _port;
    private readonly TimeSpan _scanTimeout;
    private readonly TimeSpan _readinessTimeout;
    private readonly TimeSpan _maximumSignatureAge;
    private readonly long _maximumFileSize;

    public ClamAvScanner(IConfiguration configuration)
    {
        var host = configuration["ClamAv:Host"] ?? IPAddress.Loopback.ToString();
        if (!IPAddress.TryParse(host, out _address!) || !IPAddress.IsLoopback(_address))
        {
            throw new InvalidOperationException("The ClamAV endpoint must be a loopback IP address.");
        }

        _port = ReadInt(configuration, "ClamAv:Port", 3310, 1, 65535);
        _scanTimeout = TimeSpan.FromMilliseconds(ReadInt(
            configuration, "ClamAv:ScanTimeoutMilliseconds",
            ReadInt(configuration, "ClamAv:ScanTimeoutSeconds", 60, 1, 600) * 1000, 100, 600_000));
        _readinessTimeout = TimeSpan.FromMilliseconds(ReadInt(
            configuration, "ClamAv:ReadinessTimeoutMilliseconds",
            ReadInt(configuration, "ClamAv:ReadinessTimeoutSeconds", 3, 1, 60) * 1000, 100, 60_000));
        _maximumSignatureAge = TimeSpan.FromHours(ReadInt(
            configuration, "ClamAv:MaximumSignatureAgeHours", 24, 1, 24 * 30));
        _maximumFileSize = ReadInt(
            configuration, "ClamAv:MaximumFileSizeBytes", 26_214_400, 1, 26_214_400);
    }

    public async Task<ScannerReadiness> CheckReadinessAsync(
        CancellationToken cancellationToken = default)
    {
        using var timeout = new CancellationTokenSource(_readinessTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var client = await ConnectAsync(linked.Token);
            await using var stream = client.GetStream();

            await WriteCommandAsync(stream, "zVERSION\0"u8.ToArray(), linked.Token);
            var version = await ReadReplyAsync(stream, linked.Token);
            var signatureDate = ParseSignatureDate(version);
            if (signatureDate is null)
            {
                return ScannerReadiness.Unavailable("scanner_signature_date_unknown");
            }

            var age = DateTime.UtcNow - signatureDate.Value;
            if (age < TimeSpan.FromMinutes(-5) || age > _maximumSignatureAge)
            {
                return ScannerReadiness.Unavailable("scanner_signatures_stale");
            }

            return ScannerReadiness.Ready();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ScannerReadiness.Unavailable("scanner_timeout");
        }
        catch (Exception exception) when (exception is IOException or SocketException or InvalidOperationException)
        {
            return ScannerReadiness.Unavailable("scanner_unavailable");
        }
    }

    public async Task<MalwareScanResult> ScanAsync(
        Stream content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!content.CanRead)
        {
            return MalwareScanResult.Error("invalid_scan_stream");
        }

        using var timeout = new CancellationTokenSource(_scanTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var client = await ConnectAsync(linked.Token);
            await using var stream = client.GetStream();
            await WriteCommandAsync(stream, "zINSTREAM\0"u8.ToArray(), linked.Token);

            var buffer = new byte[ChunkSize];
            var lengthPrefix = new byte[sizeof(int)];
            long totalBytes = 0;
            while (true)
            {
                var read = await content.ReadAsync(buffer.AsMemory(), linked.Token);
                if (read == 0)
                {
                    break;
                }

                totalBytes += read;
                if (totalBytes > _maximumFileSize)
                {
                    return MalwareScanResult.Error("scanner_input_too_large");
                }

                BinaryPrimitives.WriteInt32BigEndian(lengthPrefix, read);
                await stream.WriteAsync(lengthPrefix, linked.Token);
                await stream.WriteAsync(buffer.AsMemory(0, read), linked.Token);
            }

            if (totalBytes == 0)
            {
                return MalwareScanResult.Error("empty_scan_input");
            }

            BinaryPrimitives.WriteInt32BigEndian(lengthPrefix, 0);
            await stream.WriteAsync(lengthPrefix, linked.Token);
            var reply = await ReadReplyAsync(stream, linked.Token);
            if (string.Equals(reply, "stream: OK", StringComparison.OrdinalIgnoreCase))
            {
                return MalwareScanResult.Clean();
            }

            if (reply.EndsWith(" FOUND", StringComparison.OrdinalIgnoreCase))
            {
                return MalwareScanResult.Unsafe();
            }

            return MalwareScanResult.Error(
                reply.Contains("ERROR", StringComparison.OrdinalIgnoreCase)
                    ? "scanner_reported_error"
                    : "scanner_invalid_reply");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return MalwareScanResult.Error("scanner_timeout");
        }
        catch (Exception exception) when (exception is IOException or SocketException or InvalidOperationException)
        {
            return MalwareScanResult.Error("scanner_unavailable");
        }
    }

    private async Task<TcpClient> ConnectAsync(CancellationToken cancellationToken)
    {
        var client = new TcpClient(_address.AddressFamily);
        try
        {
            await client.ConnectAsync(_address, _port, cancellationToken);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task WriteCommandAsync(
        NetworkStream stream,
        ReadOnlyMemory<byte> command,
        CancellationToken cancellationToken)
    {
        await stream.WriteAsync(command, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static async Task<string> ReadReplyAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        var bytes = new List<byte>(128);
        var singleByte = new byte[1];
        while (bytes.Count <= MaximumReplyBytes)
        {
            await stream.ReadExactlyAsync(singleByte, cancellationToken);
            if (singleByte[0] == 0)
            {
                return Encoding.ASCII.GetString(bytes.ToArray()).Trim();
            }

            bytes.Add(singleByte[0]);
        }

        throw new InvalidDataException("Scanner response exceeded the protocol limit.");
    }

    private static DateTime? ParseSignatureDate(string version)
    {
        var parts = version.Split('/');
        if (parts.Length < 3)
        {
            return null;
        }

        var dateText = parts[^1].Trim();
        var formats = new[]
        {
            "ddd MMM d HH:mm:ss yyyy",
            "ddd MMM dd HH:mm:ss yyyy",
            "ddd MMM d HH:mm:ss yyyy zzz"
        };
        return DateTime.TryParseExact(
            dateText,
            formats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static int ReadInt(
        IConfiguration configuration,
        string key,
        int defaultValue,
        int minimum,
        int maximum)
    {
        if (!int.TryParse(configuration[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            value = defaultValue;
        }

        return Math.Clamp(value, minimum, maximum);
    }
}
