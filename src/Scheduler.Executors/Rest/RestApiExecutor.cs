using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Scheduler.Executors.Core;
using Scheduler.Shared.Models;
using Scheduler.Shared.Variables;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Scheduler.Executors.Rest;

public sealed class RestRequestDefinition
{
    public string Url { get; set; } = string.Empty;
    public string Method { get; set; } = "GET";
    public Dictionary<string, string>? Headers { get; set; }
    public Dictionary<string, string>? Query { get; set; }
    public string? Body { get; set; }
    public string ContentType { get; set; } = "application/json";
    public int Retries { get; set; } = 0;
    public int RetryDelaySeconds { get; set; } = 1;
    public RestAuthDefinition Auth { get; set; } = new();
}

public sealed class RestAuthDefinition
{
    public string Type { get; set; } = "None"; // None | Basic | Bearer | ApiKey | OAuth2ClientCredentials | mTLS
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? Token { get; set; }
    public string? HeaderName { get; set; }
    public string? ApiKey { get; set; }
    public string? TokenUrl { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Scope { get; set; }
    public string? ClientCertPfxBase64 { get; set; }
    public string? ClientCertPassword { get; set; }
}

public sealed class RestApiStepExecutor : IStepExecutor
{
    private readonly Func<RestAuthDefinition, HttpClient> _clientFactory;
    private static readonly IDeserializer YamlDeserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    public RestApiStepExecutor(HttpClient? sharedClient = null)
    {
        _clientFactory = sharedClient is not null
            ? _ => sharedClient
            : CreateDefaultClient;
    }

    public IReadOnlyCollection<string> SupportedStepTypes => ["rest_api"];

    public static RestRequestDefinition ParseDefinition(string raw, string format = "json")
    {
        if (string.Equals(format, "yaml", StringComparison.OrdinalIgnoreCase) ||
            raw.TrimStart().StartsWith("url:", StringComparison.OrdinalIgnoreCase))
        {
            return YamlDeserializer.Deserialize<RestRequestDefinition>(raw);
        }

        return JsonSerializer.Deserialize<RestRequestDefinition>(raw, new JsonSerializerOptions(JsonSerializerDefaults.Web))
               ?? throw new InvalidOperationException("Failed to deserialize REST request definition.");
    }

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        RestRequestDefinition def;
        using (var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson))
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("definition", out var defProp) && defProp.ValueKind == JsonValueKind.String)
            {
                var format = root.TryGetProperty("format", out var fmt) ? fmt.GetString() ?? "json" : "json";
                def = ParseDefinition(defProp.GetString() ?? "{}", format);
            }
            else
            {
                def = ParseDefinition(context.InputsJson, "json");
            }
        }

        var evaluator = new FormulaEvaluator();
        var vars = context.Variables.ToDictionary(kv => kv.Key, kv => new VariableValue(VariableType.String, kv.Value), StringComparer.Ordinal);
        string Interpolate(string value) => evaluator.Interpolate(value, vars);

        var url = Interpolate(def.Url);
        if (def.Query is { Count: > 0 })
        {
            var sep = url.Contains('?') ? "&" : "?";
            url += sep + string.Join("&", def.Query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(Interpolate(kv.Value))}"));
        }

        var client = _clientFactory(def.Auth);
        client.Timeout = TimeSpan.FromSeconds(Math.Max(1, context.TimeoutSeconds));

        var maxAttempts = Math.Max(1, def.Retries + 1);
        Exception? lastException = null;
        HttpResponseMessage? response = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(new HttpMethod(def.Method.ToUpperInvariant()), url);
                if (def.Headers is not null)
                {
                    foreach (var (k, v) in def.Headers)
                    {
                        request.Headers.TryAddWithoutValidation(k, Interpolate(v));
                    }
                }

                await ApplyAuthAsync(client, request, def.Auth, Interpolate, ct);

                if (def.Body is not null && !string.Equals(def.Method, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    request.Content = new StringContent(Interpolate(def.Body), Encoding.UTF8, def.ContentType);
                }

                response = await client.SendAsync(request, ct);
                if (response.IsSuccessStatusCode || attempt == maxAttempts)
                {
                    break;
                }
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                lastException = ex;
            }

            if (def.RetryDelaySeconds > 0 && attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(def.RetryDelaySeconds), ct);
            }
        }

        if (response is null)
        {
            return StepExecutionResult.Fail(lastException?.Message ?? "REST request failed without response.");
        }

        var body = await response.Content.ReadAsStringAsync(ct);
        var outputs = new Dictionary<string, string>
        {
            ["http_status"] = ((int)response.StatusCode).ToString(),
            ["response_body"] = body
        };

        return response.IsSuccessStatusCode
            ? StepExecutionResult.Ok($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}\n{body}", outputs)
            : StepExecutionResult.Fail($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}", (int)response.StatusCode, body);
    }

    private static async Task ApplyAuthAsync(
        HttpClient client,
        HttpRequestMessage request,
        RestAuthDefinition auth,
        Func<string, string> interpolate,
        CancellationToken ct)
    {
        switch (auth.Type.ToLowerInvariant())
        {
            case "none" or "mtls":
                break;
            case "basic":
                var creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{interpolate(auth.Username ?? "")}:{interpolate(auth.Password ?? "")}"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", creds);
                break;
            case "bearer":
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", interpolate(auth.Token ?? ""));
                break;
            case "apikey":
                request.Headers.TryAddWithoutValidation(auth.HeaderName ?? "X-API-Key", interpolate(auth.ApiKey ?? ""));
                break;
            case "oauth2clientcredentials":
            {
                var form = new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = interpolate(auth.ClientId ?? ""),
                    ["client_secret"] = interpolate(auth.ClientSecret ?? "")
                };
                if (!string.IsNullOrWhiteSpace(auth.Scope))
                {
                    form["scope"] = interpolate(auth.Scope);
                }

                var tokenResp = await client.PostAsync(interpolate(auth.TokenUrl ?? ""), new FormUrlEncodedContent(form), ct);
                tokenResp.EnsureSuccessStatusCode();
                var tokenJson = await tokenResp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(tokenJson);
                var accessToken = doc.RootElement.GetProperty("access_token").GetString() ?? string.Empty;
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                break;
            }
        }
    }

    private static HttpClient CreateDefaultClient(RestAuthDefinition auth)
    {
        if (string.Equals(auth.Type, "mTLS", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(auth.ClientCertPfxBase64))
        {
            var handler = new HttpClientHandler();
            var certBytes = Convert.FromBase64String(auth.ClientCertPfxBase64);
            var cert = X509CertificateLoader.LoadPkcs12(certBytes, auth.ClientCertPassword);
            handler.ClientCertificates.Add(cert);
            return new HttpClient(handler);
        }

        return new HttpClient();
    }
}
