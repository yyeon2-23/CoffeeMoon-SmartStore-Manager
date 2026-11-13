using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using CoffeeMoon.StoreSync.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace CoffeeMoon.StoreSync.Infrastructure.Network;

/// <summary>
/// Discovers the public IPv4 address Naver's gateway will see.
///
/// Several independent lookup services are tried in turn, and any address that is not a genuine
/// public IPv4 is rejected. That rejection matters: a VPN or mesh-network address such as a
/// Tailscale 100.64.0.0/10 address looks like a normal answer but registering it in the Naver API
/// Center would never authorize this PC's real traffic.
/// </summary>
public sealed class PublicIpProvider : IPublicIpProvider
{
    private static readonly string[] LookupEndpoints =
    [
        "https://api.ipify.org",
        "https://checkip.amazonaws.com",
        "https://ipv4.icanhazip.com",
    ];

    private readonly HttpClient _httpClient;
    private readonly ILogger<PublicIpProvider> _logger;

    /// <summary>Initializes the provider.</summary>
    public PublicIpProvider(HttpClient httpClient, ILogger<PublicIpProvider> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        if (_httpClient.Timeout == Timeout.InfiniteTimeSpan)
        {
            _httpClient.Timeout = TimeSpan.FromSeconds(10);
        }
    }

    /// <inheritdoc />
    public async Task<string?> GetPublicIpv4Async(CancellationToken cancellationToken)
    {
        foreach (string endpoint in LookupEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                string body = await _httpClient.GetStringAsync(endpoint, cancellationToken).ConfigureAwait(false);
                string candidate = body.Trim();

                if (IsPublicIpv4(candidate, out IPAddress? address))
                {
                    _logger.LogDebug("공용 IP를 확인했습니다. ({Endpoint})", endpoint);
                    return address!.ToString();
                }

                _logger.LogWarning(
                    "{Endpoint}가 공용 IPv4가 아닌 값을 반환했습니다. 다른 확인 서비스를 시도합니다.", endpoint);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
                && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("공용 IP 확인 서비스에 연결하지 못했습니다. ({Endpoint})", endpoint);
            }
        }

        _logger.LogError("공용 IPv4 주소를 확인하지 못했습니다.");
        return null;
    }

    /// <summary>
    /// True when the text is an IPv4 address that is routable on the public internet.
    /// Private, loopback, link-local, CGNAT and multicast ranges are all rejected.
    /// </summary>
    public static bool IsPublicIpv4(string? text, out IPAddress? address)
    {
        address = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (!IPAddress.TryParse(text.Trim(), out IPAddress? parsed))
        {
            return false;
        }

        if (parsed.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        byte[] octets = parsed.GetAddressBytes();

        // 0.0.0.0/8 unspecified, 127.0.0.0/8 loopback
        if (octets[0] is 0 or 127)
        {
            return false;
        }

        // 10.0.0.0/8
        if (octets[0] == 10)
        {
            return false;
        }

        // 172.16.0.0/12
        if (octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31)
        {
            return false;
        }

        // 192.168.0.0/16
        if (octets[0] == 192 && octets[1] == 168)
        {
            return false;
        }

        // 169.254.0.0/16 link-local
        if (octets[0] == 169 && octets[1] == 254)
        {
            return false;
        }

        // 100.64.0.0/10 carrier-grade NAT, which is also the Tailscale address range.
        if (octets[0] == 100 && octets[1] >= 64 && octets[1] <= 127)
        {
            return false;
        }

        // 224.0.0.0/4 multicast and 240.0.0.0/4 reserved
        if (octets[0] >= 224)
        {
            return false;
        }

        address = parsed;
        return true;
    }

    /// <summary>
    /// True when the machine currently believes it has a usable network connection.
    /// Checked before the first poll so a sign-in that happens before the network is up does not
    /// produce a spurious connection error.
    /// </summary>
    public static bool IsNetworkAvailable() => NetworkInterface.GetIsNetworkAvailable();

    /// <summary>Waits until the network is available or the timeout elapses.</summary>
    public static async Task<bool> WaitForNetworkAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (IsNetworkAvailable())
        {
            return true;
        }

        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        TimeSpan pollInterval = TimeSpan.FromSeconds(2);

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);

            if (IsNetworkAvailable())
            {
                return true;
            }
        }

        return IsNetworkAvailable();
    }
}
