namespace CostEstimationCli.Configuration;

/// <summary>
/// Validates the API base URL before any request. Only HTTPS is accepted; plain HTTP only against a loopback host and
/// only with the explicit local-development opt-in <see cref="CostEstimationSettings.AllowInsecureLoopbackHttp"/>.
/// URLs with embedded credentials are refused. Error messages never contain the URL, which could carry credentials.
/// </summary>
public static class ApiEndpoint
{
    /// <summary>Thrown when the API base URL may not be used. Nothing is sent.</summary>
    public sealed class InvalidApiUrlException(string message) : InvalidOperationException(message);

    public static Uri Validate(string? baseUrl, bool allowInsecureLoopbackHttp)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidApiUrlException("Base URL is not configured. Set CLOUDCOSTIFY_BASE_URL to the HTTPS URL of the API.");

        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http")
            || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidApiUrlException("The API base URL is not a valid absolute https:// URL.");

        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidApiUrlException(
                "The API base URL must not contain credentials (user:password@). Set the API key with CLOUDCOSTIFY_API_KEY instead.");

        if (uri.Scheme == "http" && !(allowInsecureLoopbackHttp && uri.IsLoopback))
            throw new InvalidApiUrlException(
                "The API base URL must use HTTPS. Plain HTTP is only allowed against localhost for local development and tests, "
                + "with CostEstimation:AllowInsecureLoopbackHttp=true.");

        return uri;
    }
}
