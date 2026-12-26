using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Scheduler.Executors.Core;
using Scheduler.Executors.Crypto;
using Scheduler.Executors.Database;
using Scheduler.Executors.Etl;
using Scheduler.Executors.Languages;
using Scheduler.Executors.Rest;
using Scheduler.Executors.Rules;
using Scheduler.Executors.Scripts;
using Scheduler.Executors.Transfer;
using Scheduler.Shared.Security;
using Xunit;

namespace Scheduler.Agent.Tests;

public sealed class ExecutorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sched-exec-test-{Guid.NewGuid():N}");

    public ExecutorTests() => Directory.CreateDirectory(_tempDir);

    [Fact]
    public void SecretRedactor_MasksKnownSecretsAndCommonPatterns()
    {
        var log = "Connecting with mySuperSecret123; Password=abc123; Authorization: Bearer eyJhbGciOiJIUzI1NiJ9";
        var redacted = SecretRedactor.Redact(log, ["mySuperSecret123"]);

        Assert.DoesNotContain("mySuperSecret123", redacted);
        Assert.DoesNotContain("abc123", redacted);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", redacted);
        Assert.Contains("[REDACTED]", redacted);
    }

    [Fact]
    public void SqlParameterDetector_DetectsAtAndColonParams_IgnoresLiterals()
    {
        var sql = "SELECT * FROM orders WHERE region = @region AND code = :code AND email = 'a@b.com'";
        var detected = SqlParameterDetector.DetectParameters(sql);

        Assert.Equal(["region", "code"], detected);
    }

    [Fact]
    public async Task DatabaseExecutor_RejectsUnsupportedProvider()
    {
        var exec = new DatabaseStepExecutor();
        var ctx = NewCtx("database", """{"provider":"sqlite","connectionString":"Data Source=:memory:"}""");
        var result = await exec.ExecuteAsync(ctx);

        Assert.False(result.Success);
        Assert.Contains("Unsupported", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CSharpRuntimePolicy_AllowsOnlyNet10AndNet11()
    {
        CSharpRuntimePolicy.EnsureAllowed("net10.0");
        CSharpRuntimePolicy.EnsureAllowed("net11.0");
        Assert.Throws<NotSupportedException>(() => CSharpRuntimePolicy.EnsureAllowed("net8.0"));
        Assert.Throws<NotSupportedException>(() => CSharpRuntimePolicy.EnsureAllowed("net9.0"));
    }

    [Fact]
    public async Task ZipExtractExecutor_FiltersMatchingEntries()
    {
        var zipPath = Path.Combine(_tempDir, "archive.zip");
        var destDir = Path.Combine(_tempDir, "extracted");

        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var e1 = zip.CreateEntry("report.csv");
            await using (var s = e1.Open()) await s.WriteAsync("a,b\n1,2"u8.ToArray());

            var e2 = zip.CreateEntry("ignore.tmp");
            await using (var s = e2.Open()) await s.WriteAsync("temp"u8.ToArray());
        }

        var exec = new ZipExtractStepExecutor();
        var ctx = NewCtx("zip_extract", JsonSerializer.Serialize(new { zipPath, destinationDir = destDir, filterRegex = @"\.csv$" }));
        var result = await exec.ExecuteAsync(ctx);

        Assert.True(result.Success);
        Assert.True(File.Exists(Path.Combine(destDir, "report.csv")));
        Assert.False(File.Exists(Path.Combine(destDir, "ignore.tmp")));
    }

    [Fact]
    public void PgpCryptoService_EncryptDecryptRoundTrip()
    {
        var (pub, priv) = PgpCryptoService.GenerateKeyPair("test@scheduler.local", "pass1234");
        var plain = "Top secret scheduler payload"u8.ToArray();

        var encrypted = PgpCryptoService.Encrypt(plain, pub);
        var decrypted = PgpCryptoService.Decrypt(encrypted, priv, "pass1234");

        Assert.NotEqual(plain, encrypted);
        Assert.Equal(plain, decrypted);
    }

    [Fact]
    public async Task RestApiExecutor_SupportsYamlAndBearerInterpolation()
    {
        string? capturedAuth = null;
        string? capturedUrl = null;
        using var client = new HttpClient(new StubHandler(req =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedUrl = req.RequestUri?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            };
        }));

        var yaml = """
            url: https://example.local/api/${resource}
            method: GET
            auth:
              type: Bearer
              token: ${api_token}
            """;

        var exec = new RestApiStepExecutor(client);
        var ctx = new StepExecutionContext(
            Guid.NewGuid(), Guid.NewGuid(), "rest_1", "rest_api",
            JsonSerializer.Serialize(new { format = "yaml", definition = yaml }),
            new Dictionary<string, string> { ["resource"] = "jobs", ["api_token"] = "tok_xyz" },
            _tempDir, 30, []);

        var result = await exec.ExecuteAsync(ctx);

        Assert.True(result.Success);
        Assert.Equal("Bearer tok_xyz", capturedAuth);
        Assert.Equal("https://example.local/api/jobs", capturedUrl);
    }

    [Fact]
    public async Task EtlExecutor_CsvToXlsxAndFormatGuesser_Works()
    {
        var csvPath = Path.Combine(_tempDir, "in.csv");
        var xlsxPath = Path.Combine(_tempDir, "out.xlsx");
        var sample = "id,name,amount\n1,Alpha,100\n2,Beta,250\n";
        await File.WriteAllTextAsync(csvPath, sample);

        var guess = FormatGuesser.Guess(sample);
        Assert.Equal("csv", guess.DetectedFormat);
        Assert.Equal(",", guess.Delimiter);
        Assert.True(guess.HasHeader);
        Assert.True(guess.RequiresUserConfirmation);
        Assert.Equal(["id", "name", "amount"], guess.Columns);

        var exec = new EtlStepExecutor();
        var ctx = NewCtx("etl", JsonSerializer.Serialize(new
        {
            inputPath = csvPath,
            inputFormat = "csv",
            outputPath = xlsxPath,
            outputFormat = "xlsx",
            hasHeader = true
        }));

        var result = await exec.ExecuteAsync(ctx);
        Assert.True(result.Success);
        Assert.True(File.Exists(xlsxPath));

        var roundTrip = await EtlStepExecutor.ReadAsync(xlsxPath, "xlsx", hasHeader: true);
        Assert.Equal(2, roundTrip.Count);
        Assert.Equal("Alpha", roundTrip[0]["name"]);
    }

    [Fact]
    public async Task LocalLlmFormatAssistant_WhenUnavailable_DegradesGracefully()
    {
        using var client = new HttpClient(new StubHandler(_ => throw new HttpRequestException("Connection refused")));
        var assistant = new LocalLlmFormatAssistant(client);

        var res = await assistant.AssistAsync("a\tb\n1\t2", "http://127.0.0.1:9999/v1/chat/completions");

        Assert.False(res.UsedLlmAssistant);
        Assert.True(res.RequiresUserConfirmation);
        Assert.Equal("tsv", res.DetectedFormat);
    }

    [Fact]
    public async Task RulesExecutor_FiltersRowsUsingRulesEngine()
    {
        var rulesJson = """
            [
              {
                "WorkflowName": "HighValue",
                "Rules": [
                  {
                    "RuleName": "AmountGt100",
                    "Expression": "input1.amount > 100"
                  }
                ]
              }
            ]
            """;

        var rowsJson = """[{"id":1,"amount":50},{"id":2,"amount":250}]""";

        var (valid, err) = RulesStepExecutor.ValidateRulesJson(rulesJson);
        Assert.True(valid, err);

        var exec = new RulesStepExecutor();
        var ctx = NewCtx("rules", JsonSerializer.Serialize(new
        {
            rulesJson,
            workflowName = "HighValue",
            rowsJson
        }));

        var result = await exec.ExecuteAsync(ctx);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("1", result.Outputs!["matched_count"]);
    }

    [Fact]
    public async Task EchoExecutor_ReturnsOutput()
    {
        var exec = new EchoStepExecutor();
        var result = await exec.ExecuteAsync(NewCtx("echo", """{"message":"hi"}"""));

        Assert.True(result.Success);
        Assert.Equal("hi", result.Outputs!["last_message"]);
    }

    private StepExecutionContext NewCtx(string stepType, string inputsJson) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "test_step", stepType, inputsJson, new Dictionary<string, string>(), _tempDir, 30, []);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
