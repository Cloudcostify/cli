using CostEstimationCli.Services;
using System.Text;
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
    private readonly HttpClient _httpClient;
    private readonly CostEstimationSettings _settings;
    private readonly ILogger<ApiRepository> _logger;

    public ApiRepository(
        HttpClient httpClient,
        IOptions<CostEstimationSettings> settings,
        ILogger<ApiRepository> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _settings = settings?.Value ?? throw new ArgumentNullException(nameof(settings));

        // Configure HTTP client with API key if authentication is enabled
        if (_settings.Authentication.Enabled && !string.IsNullOrEmpty(_settings.ApiKey))
        {
            _httpClient.DefaultRequestHeaders.Add("X-API-Key", _settings.ApiKey);
        }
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

        if (string.IsNullOrWhiteSpace(_settings.BaseUrl))
        {
            throw new InvalidOperationException("Base URL is not configured");
        }

        try
        {
            _logger.LogInformation("Sending cost estimation request to {BaseUrl}", _settings.BaseUrl);

            var requestedCurrency = CurrencyCode.Normalize(_settings.Currency);
            var requestUrl = CurrencyCode.WithCurrency(_settings.BaseUrl, requestedCurrency);

            var content = new StringContent(pulumiPreviewJson, Encoding.UTF8, "application/json");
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
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("API key cannot be empty", nameof(apiKey));
        }

        try
        {
            _logger.LogInformation("Validating license");

            var licenseUrl = new Uri(
                new Uri(_settings.BaseUrl),
                $"/licensing?api_key={Uri.EscapeDataString(apiKey)}");
            var response = await _httpClient.GetAsync(licenseUrl, cancellationToken);

            response.EnsureSuccessStatusCode();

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
