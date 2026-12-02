namespace Agent.Core.Web;

/// <summary>
/// Port for reading a web page as text. Adapters must allow only https and must refuse addresses on the
/// local network, so the agent cannot be used to reach internal services (SSRF).
/// </summary>
public interface IWebFetcher
{
    /// <summary>Returns the readable text of the page, truncated by the adapter.</summary>
    Task<string> FetchTextAsync(Uri url, CancellationToken cancellationToken);
}
