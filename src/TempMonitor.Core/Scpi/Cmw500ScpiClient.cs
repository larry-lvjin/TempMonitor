using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace TempMonitor.Core.Scpi;

public sealed record Cmw500RrcResult(
    bool QuerySucceeded,
    string RawRrcState,
    bool IsConnected,
    string StatusLabel,
    string? ErrorMessage = null);

/// <summary>
/// Read-only bare-TCP SCPI client for R&amp;S CMW500 (port 5025, no NI-VISA required).
/// Follows the exact VISA parsing and TCP transport conventions from KeepLTEConnect,
/// and queries LTE RRC state via SENSe:LTE:SIGNaling&lt;n&gt;:RRCState?.
/// </summary>
public sealed class Cmw500ScpiClient
{
    public const int DefaultPort = 5025;
    public TimeSpan OperationTimeout { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Parses either standard VISA string (<c>TCPIP0::172.29.0.3::INSTR</c>) or plain <c>host[:port]</c>.
    /// </summary>
    public static (string Host, int Port) ParseVisaOrHost(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new ArgumentException("CMW500 VISA 地址不能为空。", nameof(input));

        string trimmed = input.Trim();
        var visaMatch = Regex.Match(
            trimmed,
            @"^TCPIP\d*::([^:]+)(?:::(\d+))?(?:::INSTR)?$",
            RegexOptions.IgnoreCase);

        if (visaMatch.Success)
        {
            string host = visaMatch.Groups[1].Value;
            int port = visaMatch.Groups[2].Success ? int.Parse(visaMatch.Groups[2].Value) : DefaultPort;
            return (host, port);
        }

        // Also allow plain IP or IP:Port for convenience
        var parts = trimmed.Split(':');
        if (parts.Length == 1)
            return (parts[0], DefaultPort);
        if (parts.Length == 2 && int.TryParse(parts[1], out int parsedPort))
            return (parts[0], parsedPort);

        throw new FormatException($"无法识别的 CMW500 VISA/IP 地址: {input}");
    }

    /// <summary>
    /// Evaluates CMW500 RRC state response per requirement:
    /// IDLE => 断开 (false); any other active RRC state (e.g. CONN / CONNECTED) => 连接 (true).
    /// OFF / NAV / empty are treated as disconnected (断开) for safety.
    /// </summary>
    public static Cmw500RrcResult EvaluateRrcResponse(string rawResponse)
    {
        string normalized = (rawResponse ?? string.Empty).Trim().Trim('"').ToUpperInvariant();
        if (string.IsNullOrEmpty(normalized))
        {
            return new Cmw500RrcResult(false, "EMPTY", false, "断开", "CMW500 返回空响应");
        }

        bool isDisconnected =
            normalized.StartsWith("IDLE", StringComparison.Ordinal) ||
            normalized.Equals("OFF", StringComparison.Ordinal) ||
            normalized.Equals("NAV", StringComparison.Ordinal);

        return isDisconnected
            ? new Cmw500RrcResult(true, normalized, false, "断开")
            : new Cmw500RrcResult(true, normalized, true, "连接");
    }

    public async Task<string> QueryIdnAsync(string visaOrHost, CancellationToken ct)
    {
        return await QuerySingleCommandAsync(visaOrHost, "*IDN?", ct);
    }

    public async Task<Cmw500RrcResult> QueryRrcStateAsync(string visaOrHost, int lteInstance = 1, CancellationToken ct = default)
    {
        try
        {
            string raw = await QuerySingleCommandAsync(
                visaOrHost,
                $"SENSe:LTE:SIGNaling{lteInstance}:RRCState?",
                ct);
            return EvaluateRrcResponse(raw);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new Cmw500RrcResult(
                QuerySucceeded: false,
                RawRrcState: "ERROR",
                IsConnected: false,
                StatusLabel: "断开",
                ErrorMessage: ex.Message);
        }
    }

    private async Task<string> QuerySingleCommandAsync(string visaOrHost, string scpiCommand, CancellationToken ct)
    {
        var (host, port) = ParseVisaOrHost(visaOrHost);

        using var tcp = new TcpClient { NoDelay = true };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(OperationTimeout);

        await tcp.ConnectAsync(host, port, timeoutCts.Token);
        await using var stream = tcp.GetStream();
        stream.ReadTimeout = (int)OperationTimeout.TotalMilliseconds;
        stream.WriteTimeout = (int)OperationTimeout.TotalMilliseconds;

        string payload = scpiCommand.EndsWith('\n') ? scpiCommand : scpiCommand + "\n";
        byte[] bytes = Encoding.ASCII.GetBytes(payload);
        await stream.WriteAsync(bytes, timeoutCts.Token);
        await stream.FlushAsync(timeoutCts.Token);

        return await ReadLineAsync(stream, timeoutCts.Token);
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var sb = new StringBuilder(64);
        var buf = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(buf, ct);
            if (n <= 0)
                throw new IOException("CMW500 SCPI 连接已关闭。");
            if (buf[0] == (byte)'\n')
                break;
            if (buf[0] != (byte)'\r')
                sb.Append((char)buf[0]);
            if (sb.Length > 4096)
                throw new IOException("CMW500 SCPI 响应过长。");
        }
        return sb.ToString();
    }
}
