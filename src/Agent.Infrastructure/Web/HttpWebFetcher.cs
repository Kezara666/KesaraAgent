using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Agent.Core.Web;

namespace Agent.Infrastructure.Web;

/// <summary>
/// Fetches a public https page and returns its readable text. It refuses plain http, redirects, non-text
/// responses, and any host that resolves to a local, private, or link-local address, so the agent cannot
/// reach the machine or the home network through this tool.
/// </summary>
public sealed partial class HttpWebFetcher(HttpClient http) : IWebFetcher
{
    private const int MaxBytes = 1_000_000;

    public async Task<string> FetchTextAsync(Uri url, CancellationToken cancellationToken)
    {
        if (url.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Only https addresses can be fetched.");
        }

        if (!url.IsDefaultPort && url.Port != 443)
        {
            throw new InvalidOperationException("Only the default https port can be fetched.");
        }

        await EnsurePublicAddressAsync(url.DnsSafeHost, cancellationToken).ConfigureAwait(false);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("KesaraAgent/1.0");
        request.Headers.Accept.ParseAdd("text/html, text/plain, application/json;q=0.5");

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if ((int)response.StatusCode is >= 300 and < 400)
        {
            throw new InvalidOperationException("The page redirected. Ask for the final address instead.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"The page could not be read (HTTP {(int)response.StatusCode}).");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (!mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            && !mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only text pages can be read.");
        }

        var bytes = await ReadLimitedAsync(response, cancellationToken).ConfigureAwait(false);
        var text = Encoding.UTF8.GetString(bytes);

        return mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) ? ToReadableText(text) : text;
    }

    private static async Task EnsurePublicAddressAsync(string host, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }

        if (addresses.Length == 0 || addresses.Any(IsNonPublic))
        {
            throw new InvalidOperationException("The address is not a public internet address.");
        }
    }

    private static bool IsNonPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast
                || (address.GetAddressBytes()[0] & 0xFE) == 0xFC; // unique local fc00::/7
        }

        var b = address.GetAddressBytes();
        return b[0] == 0 || b[0] == 10 || b[0] == 127
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
            || b[0] >= 224;
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (buffer.Length < MaxBytes)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, MaxBytes - buffer.Length)), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static string ToReadableText(string html)
    {
        var withoutScripts = ScriptsAndStyles().Replace(html, " ");
        var withoutTags = Tags().Replace(withoutScripts, " ");
        var decoded = WebUtility.HtmlDecode(withoutTags);
        return Spaces().Replace(decoded, " ").Trim();
    }

    [GeneratedRegex(@"<(script|style)[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptsAndStyles();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
