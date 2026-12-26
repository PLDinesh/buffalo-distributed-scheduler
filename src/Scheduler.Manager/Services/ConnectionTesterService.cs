using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Amazon;
using Amazon.S3;
using Azure.Storage.Blobs;
using FluentFTP;
using Renci.SshNet;
using Scheduler.Executors.Database;

namespace Scheduler.Manager.Services;

public sealed record ConnectionTestResult(
    bool Success,
    long LatencyMs,
    string? Details = null,
    string? Error = null);

public sealed class ConnectionTesterService(IHttpClientFactory httpClientFactory)
{
    public async Task<ConnectionTestResult> TestAsync(string connectionType, string configJson, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(configJson) ? "{}" : configJson);
            var root = doc.RootElement;

            if (connectionType.StartsWith("db:", StringComparison.OrdinalIgnoreCase))
            {
                var provider = connectionType[3..];
                if (!DbConnectionFactory.SupportedProviders.Contains(provider))
                {
                    return new ConnectionTestResult(false, sw.ElapsedMilliseconds, Error: $"Unsupported database provider '{provider}'. Allowed: SqlServer, MySql, PostgreSql, Oracle.");
                }

                var cs = GetString(root, "connectionString") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(cs))
                {
                    return new ConnectionTestResult(false, sw.ElapsedMilliseconds, Error: "connectionString is required.");
                }

                await using var conn = DbConnectionFactory.Create(provider, cs);
                await conn.OpenAsync(timeoutCts.Token);
                return new ConnectionTestResult(true, sw.ElapsedMilliseconds, Details: $"Connected to {provider} ({conn.ServerVersion}).");
            }

            switch (connectionType.ToLowerInvariant())
            {
                case "transfer:sftp":
                {
                    var host = GetString(root, "host") ?? string.Empty;
                    var port = root.TryGetProperty("port", out var p) && p.TryGetInt32(out var pv) ? pv : 22;
                    var user = GetString(root, "username") ?? string.Empty;
                    var password = GetString(root, "password") ?? string.Empty;
                    var privateKey = GetString(root, "privateKeyPem");

                    Renci.SshNet.ConnectionInfo info;
                    if (!string.IsNullOrWhiteSpace(privateKey))
                    {
                        using var keyStream = new MemoryStream(Encoding.UTF8.GetBytes(privateKey));
                        var keyFile = new PrivateKeyFile(keyStream, GetString(root, "passphrase"));
                        info = new Renci.SshNet.ConnectionInfo(host, port, user, new PrivateKeyAuthenticationMethod(user, keyFile));
                    }
                    else
                    {
                        info = new Renci.SshNet.ConnectionInfo(host, port, user, new PasswordAuthenticationMethod(user, password));
                    }

                    using var client = new SftpClient(info);
                    await client.ConnectAsync(timeoutCts.Token);
                    var dir = client.WorkingDirectory;
                    client.Disconnect();
                    return new ConnectionTestResult(true, sw.ElapsedMilliseconds, Details: $"SFTP connected to {host}:{port} (pwd: {dir}).");
                }

                case "transfer:ftp":
                {
                    var host = GetString(root, "host") ?? string.Empty;
                    var port = root.TryGetProperty("port", out var p) && p.TryGetInt32(out var pv) ? pv : 21;
                    var user = GetString(root, "username") ?? "anonymous";
                    var password = GetString(root, "password") ?? string.Empty;
                    var useTls = root.TryGetProperty("useTls", out var tls) && tls.GetBoolean();
                    var passive = !root.TryGetProperty("passive", out var pas) || pas.GetBoolean();

                    using var client = new AsyncFtpClient(host, user, password, port);
                    client.Config.EncryptionMode = useTls ? FtpEncryptionMode.Explicit : FtpEncryptionMode.None;
                    client.Config.DataConnectionType = passive ? FtpDataConnectionType.AutoPassive : FtpDataConnectionType.AutoActive;
                    await client.Connect(timeoutCts.Token);
                    await client.Disconnect(timeoutCts.Token);
                    return new ConnectionTestResult(true, sw.ElapsedMilliseconds, Details: $"FTP connected to {host}:{port} (TLS: {useTls}).");
                }

                case "transfer:s3":
                {
                    var bucket = GetString(root, "bucket") ?? string.Empty;
                    var region = GetString(root, "region") ?? "us-east-1";
                    var serviceUrl = GetString(root, "serviceUrl");
                    var accessKey = GetString(root, "accessKey");
                    var secretKey = GetString(root, "secretKey");

                    var cfg = new AmazonS3Config { ForcePathStyle = !string.IsNullOrWhiteSpace(serviceUrl) };
                    if (!string.IsNullOrWhiteSpace(serviceUrl)) cfg.ServiceURL = serviceUrl;
                    else cfg.RegionEndpoint = RegionEndpoint.GetBySystemName(region);

                    using var client = !string.IsNullOrWhiteSpace(accessKey) && !string.IsNullOrWhiteSpace(secretKey)
                        ? new AmazonS3Client(accessKey, secretKey, cfg)
                        : new AmazonS3Client(cfg);

                    await client.ListObjectsV2Async(new Amazon.S3.Model.ListObjectsV2Request { BucketName = bucket, MaxKeys = 1 }, timeoutCts.Token);
                    return new ConnectionTestResult(true, sw.ElapsedMilliseconds, Details: $"S3 bucket '{bucket}' is reachable.");
                }

                case "transfer:azure_blob":
                {
                    var cs = GetString(root, "connectionString") ?? string.Empty;
                    var container = GetString(root, "container") ?? string.Empty;
                    var client = new BlobContainerClient(cs, container);
                    var exists = await client.ExistsAsync(timeoutCts.Token);
                    return exists.Value
                        ? new ConnectionTestResult(true, sw.ElapsedMilliseconds, Details: $"Azure Blob container '{container}' exists and is reachable.")
                        : new ConnectionTestResult(false, sw.ElapsedMilliseconds, Error: $"Azure Blob container '{container}' was not found.");
                }

                case "rest":
                {
                    var url = GetString(root, "baseUrl") ?? GetString(root, "url") ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        return new ConnectionTestResult(false, sw.ElapsedMilliseconds, Error: "baseUrl (or url) is required.");
                    }

                    var http = httpClientFactory.CreateClient();
                    http.Timeout = TimeSpan.FromSeconds(10);
                    using var resp = await http.GetAsync(url, timeoutCts.Token);
                    return new ConnectionTestResult(
                        resp.IsSuccessStatusCode,
                        sw.ElapsedMilliseconds,
                        Details: $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}",
                        Error: resp.IsSuccessStatusCode ? null : $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
                }

                default:
                    return new ConnectionTestResult(false, sw.ElapsedMilliseconds, Error: $"Unsupported connection type '{connectionType}'.");
            }
        }
        catch (Exception ex)
        {
            return new ConnectionTestResult(false, sw.ElapsedMilliseconds, Error: ex.Message);
        }
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
}
