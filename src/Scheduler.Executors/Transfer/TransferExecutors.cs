using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon;
using Amazon.S3;
using Amazon.S3.Model;
using Azure.Storage.Blobs;
using FluentFTP;
using Renci.SshNet;
using Scheduler.Executors.Core;

namespace Scheduler.Executors.Transfer;

public sealed class TransferStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["sftp", "ftp", "s3", "azure_blob"];

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
        var root = doc.RootElement;
        var direction = GetString(root, "direction") ?? "upload";
        var localPath = GetString(root, "localPath") ?? string.Empty;
        var remotePath = GetString(root, "remotePath") ?? string.Empty;

        return context.StepType.ToLowerInvariant() switch
        {
            "sftp" => await ExecuteSftpAsync(root, direction, localPath, remotePath, ct),
            "ftp" => await ExecuteFtpAsync(root, direction, localPath, remotePath, ct),
            "s3" => await ExecuteS3Async(root, direction, localPath, remotePath, ct),
            "azure_blob" => await ExecuteAzureBlobAsync(root, direction, localPath, remotePath, ct),
            _ => StepExecutionResult.Fail($"Unsupported transfer type '{context.StepType}'.")
        };
    }

    private static async Task<StepExecutionResult> ExecuteSftpAsync(JsonElement root, string direction, string localPath, string remotePath, CancellationToken ct)
    {
        var host = GetString(root, "host") ?? string.Empty;
        var port = root.TryGetProperty("port", out var p) && p.TryGetInt32(out var pv) ? pv : 22;
        var user = GetString(root, "username") ?? string.Empty;
        var password = GetString(root, "password");
        var privateKey = GetString(root, "privateKeyPem");

        ConnectionInfo info;
        if (!string.IsNullOrWhiteSpace(privateKey))
        {
            using var keyStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(privateKey));
            var keyFile = new PrivateKeyFile(keyStream, GetString(root, "passphrase"));
            info = new ConnectionInfo(host, port, user, new PrivateKeyAuthenticationMethod(user, keyFile));
        }
        else
        {
            info = new ConnectionInfo(host, port, user, new PasswordAuthenticationMethod(user, password ?? string.Empty));
        }

        using var client = new SftpClient(info);
        await client.ConnectAsync(ct);

        if (string.Equals(direction, "download", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await using var fs = File.Create(localPath);
            client.DownloadFile(remotePath, fs);
            client.Disconnect();
            return StepExecutionResult.Ok($"SFTP downloaded '{remotePath}' to '{localPath}'.");
        }

        await using var uploadStream = File.OpenRead(localPath);
        client.UploadFile(uploadStream, remotePath, canOverride: true);
        client.Disconnect();
        return StepExecutionResult.Ok($"SFTP uploaded '{localPath}' to '{remotePath}'.");
    }

    private static async Task<StepExecutionResult> ExecuteFtpAsync(JsonElement root, string direction, string localPath, string remotePath, CancellationToken ct)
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

        await client.Connect(ct);

        if (string.Equals(direction, "download", StringComparison.OrdinalIgnoreCase))
        {
            await client.DownloadFile(localPath, remotePath, token: ct);
            await client.Disconnect(ct);
            return StepExecutionResult.Ok($"FTP downloaded '{remotePath}' to '{localPath}'.");
        }

        await client.UploadFile(localPath, remotePath, FtpRemoteExists.Overwrite, createRemoteDir: true, token: ct);
        await client.Disconnect(ct);
        return StepExecutionResult.Ok($"FTP uploaded '{localPath}' to '{remotePath}'.");
    }

    private static async Task<StepExecutionResult> ExecuteS3Async(JsonElement root, string direction, string localPath, string remotePath, CancellationToken ct)
    {
        var bucket = GetString(root, "bucket") ?? string.Empty;
        var key = remotePath.TrimStart('/');
        var region = GetString(root, "region") ?? "us-east-1";
        var serviceUrl = GetString(root, "serviceUrl");
        var accessKey = GetString(root, "accessKey");
        var secretKey = GetString(root, "secretKey");

        var config = new AmazonS3Config
        {
            ForcePathStyle = !string.IsNullOrWhiteSpace(serviceUrl)
        };
        if (!string.IsNullOrWhiteSpace(serviceUrl))
        {
            config.ServiceURL = serviceUrl;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
        }

        using var client = !string.IsNullOrWhiteSpace(accessKey) && !string.IsNullOrWhiteSpace(secretKey)
            ? new AmazonS3Client(accessKey, secretKey, config)
            : new AmazonS3Client(config);

        if (string.Equals(direction, "download", StringComparison.OrdinalIgnoreCase))
        {
            var resp = await client.GetObjectAsync(bucket, key, ct);
            var dir = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await using var fs = File.Create(localPath);
            await resp.ResponseStream.CopyToAsync(fs, ct);
            return StepExecutionResult.Ok($"S3 downloaded s3://{bucket}/{key} to '{localPath}'.");
        }

        await client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            FilePath = localPath
        }, ct);
        return StepExecutionResult.Ok($"S3 uploaded '{localPath}' to s3://{bucket}/{key}.");
    }

    private static async Task<StepExecutionResult> ExecuteAzureBlobAsync(JsonElement root, string direction, string localPath, string remotePath, CancellationToken ct)
    {
        var connectionString = GetString(root, "connectionString") ?? string.Empty;
        var container = GetString(root, "container") ?? string.Empty;
        var blobName = remotePath.TrimStart('/');

        var blobClient = new BlobContainerClient(connectionString, container).GetBlobClient(blobName);

        if (string.Equals(direction, "download", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await blobClient.DownloadToAsync(localPath, ct);
            return StepExecutionResult.Ok($"Azure Blob downloaded '{container}/{blobName}' to '{localPath}'.");
        }

        await blobClient.UploadAsync(localPath, overwrite: true, ct);
        return StepExecutionResult.Ok($"Azure Blob uploaded '{localPath}' to '{container}/{blobName}'.");
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
}

public sealed class ZipExtractStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["zip_extract"];

    public Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
        var root = doc.RootElement;
        var zipPath = root.TryGetProperty("zipPath", out var z) ? z.GetString() ?? string.Empty : string.Empty;
        var destDir = root.TryGetProperty("destinationDir", out var d) ? d.GetString() ?? context.WorkspaceDirectory : context.WorkspaceDirectory;
        var pattern = root.TryGetProperty("filterRegex", out var f) ? f.GetString() : null;
        var cleanup = root.TryGetProperty("cleanupArchive", out var c) && c.GetBoolean();

        if (!File.Exists(zipPath))
        {
            return Task.FromResult(StepExecutionResult.Fail($"ZIP archive not found: '{zipPath}'."));
        }

        Directory.CreateDirectory(destDir);
        var regex = string.IsNullOrWhiteSpace(pattern) ? null : new Regex(pattern, RegexOptions.IgnoreCase);
        var extractedFiles = new List<string>();

        using (var archive = ZipFile.OpenRead(zipPath))
        {
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                if (regex is not null && !regex.IsMatch(entry.FullName))
                {
                    continue;
                }

                var targetPath = Path.GetFullPath(Path.Combine(destDir, entry.FullName));
                if (!targetPath.StartsWith(Path.GetFullPath(destDir), StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(StepExecutionResult.Fail($"Unsafe ZIP entry path detected: '{entry.FullName}'."));
                }

                var entryDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(entryDir))
                {
                    Directory.CreateDirectory(entryDir);
                }

                entry.ExtractToFile(targetPath, overwrite: true);
                extractedFiles.Add(entry.FullName);
            }
        }

        if (cleanup)
        {
            File.Delete(zipPath);
        }

        return Task.FromResult(StepExecutionResult.Ok(
            $"Extracted {extractedFiles.Count} matching file(s) from '{zipPath}'.",
            new Dictionary<string, string>
            {
                ["extracted_count"] = extractedFiles.Count.ToString(),
                ["extracted_files"] = JsonSerializer.Serialize(extractedFiles)
            }));
    }
}
