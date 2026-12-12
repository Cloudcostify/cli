using CostEstimationCli.Services;
using CostEstimationCli.Services.Sanitization;
using System.Text;
using System.Text.RegularExpressions;
using CostEstimationCli.Configuration;
using CostEstimationCli.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

namespace CostEstimationCli.Repositories;

/// <summary>
/// Repository implementation for API communication
/// </summary>
public class ApiRepository : IApiRepository
{
    /// <summary>The only place an API key is sent: a request header, never the URL.</summary>
    public const string ApiKeyHeader = "X-API-Key";

    // Printable token characters only. Checked before the key reaches HttpHeaders, whose format errors echo the value.
    private static readonly Regex ApiKeyShape = new("^[A-Za-z0-9._~+/=-]{8,512}\\z", RegexOptions.CultureInvariant);

    private readonly HttpClient _httpClient;
    private readonly CostEstimationSettings _settings;
    private readonly ILogger<ApiRepository> _logger;
    private readonly IPayloadSanitizer _sanitizer;

    public ApiRepository(
        HttpClient httpClient,
        IOptions<CostEstimationSettings> settings,
        ILogger<ApiRepository> logger,
        IPayloadSanitizer sanitizer)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _settings = settings?.Value ?? throw new ArgumentNullException(nameof(settings));
        _sanitizer = sanitizer ?? throw new ArgumentNullException(nameof(sanitizer));

        // Configure HTTP client with API key if authentication is enabled
        if (_settings.Authentication.Enabled && !string.IsNullOrEmpty(_settings.ApiKey))
        {
            EnsureValidApiKey(_settings.ApiKey, nameof(settings));
            _httpClient.DefaultRequestHeaders.Add(ApiKeyHeader, _settings.ApiKey);
        }
    }

    /// <summary>Throws without echoing the key when it is empty or has characters a header cannot carry.</summary>
    private static void EnsureValidApiKey(string apiKey, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("API key cannot be empty", parameterName);
        if (!ApiKeyShape.IsMatch(apiKey))
            throw new ArgumentException("API key has an invalid format.", parameterName);
    }

    /// <inheritdoc />
    public async Task<CostEstimateResponseModel> GetCostEstimateAsync(
        string pulumiPreviewJson,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pulumiPreviewJson))
        {
            throw new ArgumentException("Pulumi preview JSON cannot be empty", nameof(pulumiPreviewJson));
        }

        // HTTPS only (plain HTTP just for explicit local loopback runs), no embedded credentials. Checked before
        // anything is logged or sent.
        var baseUri = ApiEndpoint.Validate(_settings.BaseUrl, _settings.AllowInsecureLoopbackHttp);

        // Every payload leaves through the sanitizer's explicit allowlist. Unknown shapes throw here, before any request.
        var outboundPayload = _sanitizer.Sanitize(pulumiPreviewJson);

        try
        {
            _logger.LogInformation("Sending cost estimation request to {BaseUrl}", baseUri.GetLeftPart(UriPartial.Path));

            var requestedCurrency = CurrencyCode.Normalize(_settings.Currency);
            var requestUrl = CurrencyCode.WithCurrency(baseUri.AbsoluteUri, requestedCurrency);

            var content = new StringContent(outboundPayload, Encoding.UTF8, "application/json");
            var response = await _httpClient.PostAsync(requestUrl, content, cancellationToken);

            response.EnsureSuccessStatusCode();

            var responseString = await response.Content.ReadAsStringAsync(cancellationToken);
            var costEstimate = JsonConvert.DeserializeObject<CostEstimateResponseModel>(responseString);

            if (costEstimate == null)
            {
                throw new InvalidOperationException("Failed to deserialize cost estimate response");
            }

            // Fail closed: never show amounts in a currency other than the one requested.
            if (requestedCurrency is not null
                && !string.Equals(costEstimate.currency, requestedCurrency, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Requested currency {requestedCurrency} but the API returned " +
                    $"{(string.IsNullOrWhiteSpace(costEstimate.currency) ? "none" : costEstimate.currency)}; " +
                    "the pricing service may not support this currency yet.");
            }

            _logger.LogInformation("Cost estimation received successfully");
            return costEstimate;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "HTTP error occurred while getting cost estimate");
            throw;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to deserialize API response");
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<LicenseResponseModel> ValidateLicenseAsync(
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        EnsureValidApiKey(apiKey, nameof(apiKey));

        // HTTPS only (plain HTTP just for explicit local loopback runs), no embedded credentials. Checked before
        // anything is logged or sent.
        var baseUri = ApiEndpoint.Validate(_settings.BaseUrl, _settings.AllowInsecureLoopbackHttp);

        try
        {
            _logger.LogInformation("Validating license");

            // The key travels in a header of this one request: never in the URL, never on the shared client.
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "/licensing"));
            request.Headers.Add(ApiKeyHeader, apiKey);
            using var response = await _httpClient.SendAsync(request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"License validation failed with status {(int)response.StatusCode}.", null, response.StatusCode);
            }

            var responseString = await response.Content.ReadAsStringAsync(cancellationToken);
            var licenseResponse = JsonConvert.DeserializeObject<LicenseResponseModel>(responseString);

            if (licenseResponse == null)
            {
                throw new InvalidOperationException("Failed to deserialize license response");
            }

            _logger.LogInformation("License validation completed: {IsAuthorized}", licenseResponse.IsAuthorized);
            return licenseResponse;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "HTTP error occurred while validating license");
            throw;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to deserialize license response");
            throw;
        }
    }
}
