using CostEstimationCli.Configuration;
using FluentAssertions;
using TUnit.Core;

namespace CostEstimationCli.Tests.Configuration;

/// <summary>Which API base URLs the CLI may send to: HTTPS, or plain HTTP to loopback with the explicit local opt-in.</summary>
public class ApiEndpointTests
{
    private static readonly string Secret = "p" + Guid.NewGuid().ToString("N");

    [Test]
    [Arguments("https://api.cloudcostify.io/api/cost-estimates", false)]
    [Arguments("https://api.cloudcostify.io:8443/api?v=2", false)]
    [Arguments("http://localhost:5178/api/cost-estimates", true)]
    [Arguments("http://127.0.0.1:5178/api", true)]
    [Arguments("http://[::1]:5178/api", true)]
    public void HttpsOrExplicitLocalLoopbackHttpIsAccepted(string url, bool optIn)
    {
        ApiEndpoint.Validate(url, optIn).Host.Should().NotBeEmpty();
    }

    public static IEnumerable<(string Url, bool OptIn, string Message)> Refused() =>
    [
        ("http://localhost:5178/api", false, "*must use HTTPS*"),
        ("http://api.cloudcostify.io/api", true, "*must use HTTPS*"),
        ("http://127.0.0.1.nip.io/api", true, "*must use HTTPS*"),
        ("http://10.0.0.5/api", true, "*must use HTTPS*"),
        ("ftp://api.cloudcostify.io/api", true, "*not a valid*"),
        ("file:///etc/passwd", true, "*not a valid*"),
        ("api.cloudcostify.io/api", true, "*not a valid*"),
        ("/api/cost-estimates", true, "*not a valid*"),
        ("https://api.cloudcostify.io/api#fragment", false, "*not a valid*"),
        ("", false, "*not configured*"),
        ("   ", false, "*not configured*")
    ];

    [Test]
    [MethodDataSource(nameof(Refused))]
    public void EverythingElseIsRefused(string url, bool optIn, string message)
    {
        var act = () => ApiEndpoint.Validate(url, optIn);

        act.Should().Throw<ApiEndpoint.InvalidApiUrlException>().WithMessage(message);
    }

    [Test]
    [Arguments("https://user:{0}@api.cloudcostify.io/api")]
    [Arguments("https://{0}@api.cloudcostify.io/api")]
    [Arguments("http://svc:{0}@localhost:5178/api")]
    public void UrlsWithEmbeddedCredentialsAreRefusedWithoutEchoingThem(string template)
    {
        var url = string.Format(template, Secret);

        var act = () => ApiEndpoint.Validate(url, allowInsecureLoopbackHttp: true);

        act.Should().Throw<ApiEndpoint.InvalidApiUrlException>().WithMessage("*must not contain credentials*")
            .Which.ToString().Should().NotContain(Secret);
    }
}
