using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Scheduler.Executors.Core;

namespace Scheduler.Executors.Cloud;

public sealed class AzureServiceBusStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["azure_service_bus_publish"];

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
            var root = doc.RootElement;

            var connectionString = GetString(root, "connectionString");
            var queueOrTopic = GetString(root, "queueOrTopicName");
            var messageBody = root.TryGetProperty("messageBody", out var mb)
                ? (mb.ValueKind == JsonValueKind.String ? mb.GetString() ?? string.Empty : mb.GetRawText())
                : string.Empty;

            if (string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(queueOrTopic))
            {
                return StepExecutionResult.Fail("azure_service_bus_publish requires 'connectionString' and 'queueOrTopicName'.");
            }

            await using var client = new ServiceBusClient(connectionString);
            await using var sender = client.CreateSender(queueOrTopic);

            var msg = new ServiceBusMessage(messageBody)
            {
                ContentType = GetString(root, "contentType") ?? "application/json",
                Subject = GetString(root, "subject")
            };

            await sender.SendMessageAsync(msg, ct);
            return StepExecutionResult.Ok($"Published message to Azure Service Bus '{queueOrTopic}'.", new Dictionary<string, string>
            {
                ["messageId"] = msg.MessageId ?? string.Empty
            });
        }
        catch (Exception ex)
        {
            return StepExecutionResult.Fail($"Azure Service Bus publish failed: {ex.Message}", exitCode: 1, logOutput: ex.ToString());
        }
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
}
