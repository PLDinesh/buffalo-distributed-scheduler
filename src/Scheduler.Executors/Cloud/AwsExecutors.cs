using System.Text;
using System.Text.Json;
using Amazon;
using Amazon.Lambda;
using Amazon.Lambda.Model;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using Scheduler.Executors.Core;

namespace Scheduler.Executors.Cloud;

public sealed class AwsLambdaStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["aws_lambda_invoke"];

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
            var root = doc.RootElement;

            var functionName = GetString(root, "functionName");
            if (string.IsNullOrWhiteSpace(functionName))
            {
                return StepExecutionResult.Fail("aws_lambda_invoke requires 'functionName'.");
            }

            var regionName = GetString(root, "region") ?? "us-east-1";
            var payload = root.TryGetProperty("payloadJson", out var p)
                ? (p.ValueKind == JsonValueKind.String ? p.GetString() ?? "{}" : p.GetRawText())
                : "{}";
            var invocationType = string.Equals(GetString(root, "invocationType"), "Event", StringComparison.OrdinalIgnoreCase)
                ? InvocationType.Event
                : InvocationType.RequestResponse;

            var region = RegionEndpoint.GetBySystemName(regionName);
            var accessKey = GetString(root, "accessKey");
            var secretKey = GetString(root, "secretKey");

            using var client = !string.IsNullOrWhiteSpace(accessKey) && !string.IsNullOrWhiteSpace(secretKey)
                ? new AmazonLambdaClient(new BasicAWSCredentials(accessKey, secretKey), region)
                : new AmazonLambdaClient(region);

            var response = await client.InvokeAsync(new InvokeRequest
            {
                FunctionName = functionName,
                InvocationType = invocationType,
                Payload = payload
            }, ct);

            var responseText = string.Empty;
            if (response.Payload is { Length: > 0 })
            {
                using var reader = new StreamReader(response.Payload, Encoding.UTF8);
                responseText = await reader.ReadToEndAsync(ct);
            }

            var outputs = new Dictionary<string, string>
            {
                ["statusCode"] = response.StatusCode.ToString(),
                ["responsePayload"] = responseText
            };

            if (!string.IsNullOrEmpty(response.FunctionError))
            {
                return StepExecutionResult.Fail($"Lambda function error ({response.FunctionError}): {responseText}", exitCode: 1, logOutput: responseText);
            }

            return StepExecutionResult.Ok($"Invoked Lambda '{functionName}' (HTTP {response.StatusCode}).\n{responseText}", outputs);
        }
        catch (Exception ex)
        {
            return StepExecutionResult.Fail($"AWS Lambda invocation failed: {ex.Message}", exitCode: 1, logOutput: ex.ToString());
        }
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
}

public sealed class AwsSqsStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["aws_sqs_publish"];

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
            var root = doc.RootElement;

            var queueUrl = GetString(root, "queueUrl");
            var messageBody = root.TryGetProperty("messageBody", out var mb)
                ? (mb.ValueKind == JsonValueKind.String ? mb.GetString() ?? string.Empty : mb.GetRawText())
                : string.Empty;

            if (string.IsNullOrWhiteSpace(queueUrl))
            {
                return StepExecutionResult.Fail("aws_sqs_publish requires 'queueUrl'.");
            }

            var regionName = GetString(root, "region") ?? "us-east-1";
            var region = RegionEndpoint.GetBySystemName(regionName);
            var accessKey = GetString(root, "accessKey");
            var secretKey = GetString(root, "secretKey");

            using var client = !string.IsNullOrWhiteSpace(accessKey) && !string.IsNullOrWhiteSpace(secretKey)
                ? new AmazonSQSClient(new BasicAWSCredentials(accessKey, secretKey), region)
                : new AmazonSQSClient(region);

            var req = new SendMessageRequest
            {
                QueueUrl = queueUrl,
                MessageBody = messageBody,
                MessageGroupId = GetString(root, "messageGroupId"),
                MessageDeduplicationId = GetString(root, "messageDeduplicationId")
            };

            var response = await client.SendMessageAsync(req, ct);
            var outputs = new Dictionary<string, string>
            {
                ["messageId"] = response.MessageId ?? string.Empty
            };

            return StepExecutionResult.Ok($"Published SQS message {response.MessageId} to {queueUrl}.", outputs);
        }
        catch (Exception ex)
        {
            return StepExecutionResult.Fail($"AWS SQS publish failed: {ex.Message}", exitCode: 1, logOutput: ex.ToString());
        }
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
}
