using System.Net;
using Microsoft.Extensions.Http;
using Xunit;

namespace DataLoader.Gaslytics.Tests;

/// <summary>
/// 🔒 The Basic credential, its password half and its Base64 form (the <c>Authorization</c> header
/// value IS the secret) never reach an exception message, a load-log row or a log line, and the
/// platform's <c>ErrorTextRedactor</c> rules apply to every quoted vendor text (design §3, §12a item 22).
/// </summary>
public class GaslyticsSecretsTests
{
    private const string Uri = "https://api.ci.spglobal.com/analytics/gas/na-gas/v1/pipeline-flows?page=1";

    private static void AssertClean(string? text, string where)
    {
        if (text is null) return;
        Assert.False(text.Contains(Make.Credential, StringComparison.Ordinal), $"{where} carries the raw credential: {text}");
        Assert.False(text.Contains(Make.Base64, StringComparison.Ordinal), $"{where} carries the Base64 credential: {text}");
        Assert.False(text.Contains(Make.Password, StringComparison.Ordinal), $"{where} carries the password: {text}");
    }

    /// <summary>A body that echoes the secret every way it could.</summary>
    private static string Echo => $"bad header 'Basic {Make.Base64}' for {Make.Credential} (password {Make.Password})";

    [Fact]
    public void RedactRemovesTheCredentialItsPasswordAndItsBase64Form()
    {
        var redacted = GaslyticsHttp.Redact(Echo, Make.Credential);
        AssertClean(redacted, "Redact");
        Assert.Contains("***REDACTED***", redacted);
        Assert.Contains("bad header", redacted);
    }

    [Fact]
    public void RedactAppliesThePlatformRedactorRulesEvenWithoutAResolvedCredential()
    {
        foreach (var credential in new[] { Make.Credential, "SEE_DB", null })
        {
            var r = GaslyticsHttp.Redact("password=hunter2 at https://host.example.com/x?api_key=abc123 {\"api_key\":\"zzz999\"}", credential);
            Assert.DoesNotContain("hunter2", r);
            Assert.DoesNotContain("abc123", r);
            Assert.DoesNotContain("zzz999", r);
        }
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(422)]
    [InlineData(500)]
    public async Task AnErrorStatusQuotingTheCredentialIsRedacted(int status)
    {
        foreach (var body in new[]
                 {
                     $"{{\"status\":{status},\"error\":\"x\",\"cause\":\"{Echo}\"}}",
                     Echo
                 })
        {
            var api = Make.Api(new StubHandler((_, _) => Http.Status(status, body)), Make.Settings());
            var ex = await Record.ExceptionAsync(() => api.GetJsonAsync(Uri, "unit page 1", CancellationToken.None));
            Assert.NotNull(ex);
            AssertClean(ex!.Message, $"HTTP {status} exception");
        }
    }

    [Fact]
    public async Task A200ErrorEnvelopeQuotingTheCredentialIsRedacted()
    {
        var api = Make.Api(new StubHandler((_, _) => Http.Ok($"{{\"status\":500,\"error\":\"x\",\"cause\":\"{Echo}\"}}")), Make.Settings());
        var ex = await Assert.ThrowsAsync<GaslyticsUnitException>(() => api.GetJsonAsync(Uri, "unit page 1", CancellationToken.None));
        AssertClean(ex.Message, "200 error envelope");
    }

    [Fact]
    public async Task TheRetryLogNeverCarriesTheCredential()
    {
        var log = new ListLogger();
        var http = new StubHandler((_, n) => n == 1 ? throw new HttpRequestException($"connection reset; {Echo}") : Http.Ok("{}"));
        var client = new HttpClient(new PolicyHttpMessageHandler(GaslyticsHttp.Build(2, 1, 10, log, () => Make.Credential))
        {
            InnerHandler = http
        });

        using var response = await client.GetAsync(Uri);

        Assert.Contains(log.Entries, e => e.Text.Contains("retry 1"));
        AssertClean(log.All, "retry log");
    }

    [Fact]
    public async Task TheRequestLogCarriesTheUriButNeverTheHeader()
    {
        var log = new ListLogger();
        var http = new StubHandler((_, _) => Http.Ok("{\"metadata\":{\"count\":0},\"results\":[]}"));
        var auth = new GaslyticsBasicAuthHandler(Microsoft.Extensions.Options.Options.Create(Make.Settings())) { InnerHandler = http };
        var api = new GaslyticsApiClient(new HttpClient(auth), Make.Settings(), log);

        using var doc = await api.GetJsonAsync(Uri, "unit page 1", CancellationToken.None);

        Assert.Equal($"Basic {Make.Base64}", Assert.Single(http.Requests).Authorization);
        Assert.Contains(log.Entries, e => e.Text.Contains("pipeline-flows?page=1"));
        AssertClean(log.All, "request log");
    }

    /// <summary>
    /// The pipeline's own redaction: an exception that reaches it carrying the secret (a transport
    /// error quoting a header) is redacted in the load-log row, the failed-unit capture and the log.
    /// </summary>
    [Fact]
    public async Task AFailedUnitNeverCarriesTheCredentialIntoTheLoadLogTheResultOrTheLog()
    {
        var http = new StubHandler((_, _) => throw new HttpRequestException($"proxy refused; Authorization: Basic {Make.Base64}; {Echo}"));
        var h = GaslyticsPipelineTests.Build(GaslyticsDescriptors.DemandForecast, http, Make.Settings());

        var result = await h.Pipeline.ExecuteAsync(Make.Context(Make.Today.AddHours(10).AddMinutes(10)));

        Assert.False(result.Success);
        var failed = Assert.Single(h.LoadLog.Failed);
        Assert.Contains("proxy refused", failed.Message);
        AssertClean(failed.Message, "load-log failure");
        foreach (var unit in result.FailedUnits)
        {
            AssertClean(unit.ErrorText, "FailedWorkUnit.ErrorText");
            AssertClean(unit.StackTrace, "FailedWorkUnit.StackTrace");
        }

        AssertClean(result.ErrorMessage, "result");
        AssertClean(h.Log.All, "pipeline log");
    }

    [Fact]
    public void ConfigurationWarningsAndValidationErrorsNeverNameTheCredential()
    {
        const string noColon = "tokenOnlySecretValue123";
        var log = new ListLogger();
        var s = Make.Settings(x =>
        {
            x.BasicCredential = noColon;
            x.DailyRequestBudget = 0;
            x.BaseUrl = "http://insecure.example.com/";
        });

        GaslyticsModule.WarnAboutConfiguration(s, log);
        var errors = string.Join("; ", s.Validate());

        Assert.Contains(log.Entries, e => e.Text.Contains("has no ':'"));
        Assert.DoesNotContain(noColon, log.All);
        Assert.NotEmpty(errors);
        Assert.DoesNotContain(noColon, errors);

        var resolved = Make.Settings(x => x.DailyRequestBudget = 0);
        AssertClean(string.Join("; ", resolved.Validate()), "Validate()");
    }

    [Fact]
    public void TheBasicHeaderIsBase64OfUserColonPassword() =>
        Assert.Equal("Z2FzdXNlcjpTM2NyM3QtUGE1NXcwcmQh", GaslyticsHttp.BasicHeaderValue(Make.Credential));
}
