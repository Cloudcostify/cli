using System.Net;
using System.Text;
using CostEstimationCli.Configuration;
using CostEstimationCli.Repositories;
using CostEstimationCli.Services;
using CostEstimationCli.Services.Sanitization;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using TUnit.Core;

namespace CostEstimationCli.Tests.Services;

public class CurrencyTests
{
    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly string _body;

        public CapturingHandler(string body) => _body = body;

        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private static ApiRepository Repository(CapturingHandler handler, string? currency, string baseUrl = "http://localhost/api/cost-estimates")
    {
        var settings = Substitute.For<IOptions<CostEstimationSettings>>();
        settings.Value.Returns(new CostEstimationSettings { BaseUrl = baseUrl, Currency = currency, AllowInsecureLoopbackHttp = true });
        return new ApiRepository(new HttpClient(handler), settings, Substitute.For<ILogger<ApiRepository>>(), new PayloadSanitizer());
    }

    private static string Response(string currency) =>
        "{\"currency\":\"" + currency + "\",\"cloudProvider\":\"Azure\",\"aggregateCosts\":{\"PerMonth\":10},\"cloudResources\":[]}";

    // ---- CurrencyCode ----

    [Test]
    [Arguments("dkk", "DKK")]
    [Arguments(" Eur ", "EUR")]
    [Arguments("USD", "USD")]
    public void Normalize_UppercasesValidCodes(string input, string expected) =>
        CurrencyCode.Normalize(input).Should().Be(expected);

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    public void Normalize_TreatsBlankAsNotSet(string? input) =>
        CurrencyCode.Normalize(input).Should().BeNull();

    [Test]
    [Arguments("DK")]
    [Arguments("DKKK")]
    [Arguments("D1K")]
    [Arguments("DKK&x=1")]
    [Arguments("kr.")]
    public void Normalize_RejectsInvalidCodes(string input)
    {
        var act = () => CurrencyCode.Normalize(input);
        act.Should().Throw<ArgumentException>();
    }

    [Test]
    public void FromArgs_ReadsTheFlag_AndIgnoresOtherArguments()
    {
        CurrencyCode.FromArgs(["--budget", "100", "--currency", "dkk"]).Should().Be("DKK");
        CurrencyCode.FromArgs(["--budget", "100"]).Should().BeNull();
    }

    [Test]
    public void FromArgs_RejectsAMissingValue()
    {
        var act = () => CurrencyCode.FromArgs(["--currency"]);
        act.Should().Throw<ArgumentException>();
    }

    [Test]
    public void WithCurrency_AppendsToTheQueryString()
    {
        CurrencyCode.WithCurrency("http://h/api", null).Should().Be("http://h/api");
        CurrencyCode.WithCurrency("http://h/api", "DKK").Should().Be("http://h/api?currency=DKK");
        CurrencyCode.WithCurrency("http://h/api?x=1", "DKK").Should().Be("http://h/api?x=1&currency=DKK");
    }

    [Test]
    public void Format_KeepsDollarsForUsd_AndShowsTheCodeForOthers()
    {
        CurrencyCode.Format(1234.5m, "USD").Should().Be("$1,234.50");
        CurrencyCode.Format(1234.5m, null).Should().Be("$1,234.50");
        CurrencyCode.Format(1234.5m, "dkk").Should().Be("1,234.50 DKK");
    }

    // ---- ApiRepository ----

    [Test]
    public async Task Api_RequestsTheCurrency_AndAcceptsAMatchingResponse()
    {
        var handler = new CapturingHandler(Response("DKK"));

        var estimate = await Repository(handler, "DKK").GetCostEstimateAsync("{\"steps\":[]}");

        handler.RequestUri!.Query.Should().Be("?currency=DKK");
        estimate.currency.Should().Be("DKK");
    }

    [Test]
    public async Task Api_WithoutACurrency_SendsNoQuery_AndKeepsTheDefault()
    {
        var handler = new CapturingHandler(Response("USD"));

        var estimate = await Repository(handler, null).GetCostEstimateAsync("{\"steps\":[]}");

        handler.RequestUri!.Query.Should().BeEmpty();
        estimate.currency.Should().Be("USD");
    }

    [Test]
    public async Task Api_FailsClosed_WhenTheResponseIsInAnotherCurrency()
    {
        var handler = new CapturingHandler(Response("USD"));

        var act = async () => await Repository(handler, "DKK").GetCostEstimateAsync("{\"steps\":[]}");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("DKK").And.Contain("USD");
    }

    [Test]
    public async Task Api_FailsClosed_WhenTheResponseHasNoCurrency()
    {
        var handler = new CapturingHandler("{\"cloudProvider\":\"Azure\",\"aggregateCosts\":{},\"cloudResources\":[]}");

        var act = async () => await Repository(handler, "DKK").GetCostEstimateAsync("{\"steps\":[]}");

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Test]
    public async Task Api_AppendsToAnExistingQueryString()
    {
        var handler = new CapturingHandler(Response("EUR"));

        await Repository(handler, "EUR", "http://localhost/api?v=2").GetCostEstimateAsync("{\"steps\":[]}");

        handler.RequestUri!.Query.Should().Be("?v=2&currency=EUR");
    }
}
