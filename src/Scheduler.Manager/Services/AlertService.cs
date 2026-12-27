using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Scheduler.Manager.Data;
using Scheduler.Manager.Data.Entities;
using Scheduler.Manager.Options;
using Scheduler.Shared.Models;

namespace Scheduler.Manager.Services;

public sealed class AlertService(
    SchedulerDbContext db,
    IHttpClientFactory httpClientFactory,
    IOptions<SchedulerManagerOptions> options,
    ILogger<AlertService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<AlertInstance?> RaiseAlertAsync(
        AlertEventType eventType,
        string severity,
        string title,
        string message,
        Guid? workflowId = null,
        Guid? runId = null,
        Guid? stepRunId = null,
        Guid? agentId = null,
        CancellationToken ct = default)
    {
        var eventName = eventType.ToString();

        // Deduplicate open alerts with the same event/target tuple
        var existingOpen = await db.AlertInstances
            .FirstOrDefaultAsync(a =>
                a.EventType == eventName &&
                a.WorkflowRunId == runId &&
                a.StepRunId == stepRunId &&
                a.AgentId == agentId &&
                a.Status != nameof(AlertStatus.Resolved), ct);

        if (existingOpen is not null)
        {
            return existingOpen;
        }

        var alert = new AlertInstance
        {
            Id = Guid.NewGuid(),
            WorkflowId = workflowId,
            WorkflowRunId = runId,
            StepRunId = stepRunId,
            AgentId = agentId,
            EventType = eventName,
            Severity = severity,
            Status = nameof(AlertStatus.New),
            Title = title,
            Message = message,
            CreatedAtUtc = DateTime.UtcNow
        };

        db.AlertInstances.Add(alert);
        await db.SaveChangesAsync(ct);

        var rules = await db.AlertRules
            .AsNoTracking()
            .Where(r => r.IsEnabled && r.EventType == eventName && (r.WorkflowId == null || r.WorkflowId == workflowId))
            .ToListAsync(ct);

        foreach (var rule in rules)
        {
            try
            {
                if (string.Equals(rule.ChannelType, nameof(AlertChannelType.Webhook), StringComparison.OrdinalIgnoreCase))
                {
                    await DeliverWebhookAsync(rule, alert, ct);
                }
                else if (string.Equals(rule.ChannelType, nameof(AlertChannelType.Email), StringComparison.OrdinalIgnoreCase))
                {
                    await DeliverEmailAsync(rule, alert, ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Alert delivery failed for rule {RuleName} ({ChannelType}).", rule.Name, rule.ChannelType);
            }
        }

        return alert;
    }

    private async Task DeliverWebhookAsync(AlertRule rule, AlertInstance alert, CancellationToken ct)
    {
        string? url = null;
        try
        {
            using var doc = JsonDocument.Parse(rule.TargetConfigJson);
            if (doc.RootElement.TryGetProperty("url", out var u))
            {
                url = u.GetString();
            }
        }
        catch
        {
            logger.LogWarning("Alert rule {RuleName} has invalid TargetConfigJson.", rule.Name);
            return;
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var payload = JsonSerializer.Serialize(new
        {
            alert.Id,
            alert.EventType,
            alert.Severity,
            alert.Title,
            alert.Message,
            alert.WorkflowId,
            alert.WorkflowRunId,
            alert.StepRunId,
            alert.AgentId,
            alert.CreatedAtUtc
        }, JsonOptions);

        var client = httpClientFactory.CreateClient("alerts");
        var delays = new[] { TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) };

        for (var attempt = 0; attempt < delays.Length; attempt++)
        {
            if (delays[attempt] > TimeSpan.Zero)
            {
                await Task.Delay(delays[attempt], ct);
            }

            try
            {
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var response = await client.PostAsync(url, content, ct);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }

                var code = (int)response.StatusCode;
                if (code >= 400 && code < 500 && code != 429)
                {
                    logger.LogWarning("Webhook alert rule {RuleName} returned non-retryable HTTP {StatusCode}.", rule.Name, code);
                    return;
                }
            }
            catch (Exception ex) when (attempt < delays.Length - 1)
            {
                logger.LogDebug(ex, "Retrying webhook alert rule {RuleName} (attempt {Attempt}).", rule.Name, attempt + 1);
            }
        }
    }

    private async Task DeliverEmailAsync(AlertRule rule, AlertInstance alert, CancellationToken ct)
    {
        var smtp = options.Value.Smtp;
        if (string.IsNullOrWhiteSpace(smtp.Host))
        {
            logger.LogWarning("SMTP host is not configured; skipping email alert rule {RuleName}.", rule.Name);
            return;
        }

        var recipients = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(rule.TargetConfigJson);
            if (doc.RootElement.TryGetProperty("to", out var toEl))
            {
                if (toEl.ValueKind == JsonValueKind.Array)
                {
                    recipients.AddRange(toEl.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(x => !string.IsNullOrWhiteSpace(x)));
                }
                else if (toEl.ValueKind == JsonValueKind.String)
                {
                    var raw = toEl.GetString() ?? string.Empty;
                    recipients.AddRange(raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }
            }
        }
        catch
        {
            logger.LogWarning("Email alert rule {RuleName} has invalid TargetConfigJson.", rule.Name);
            return;
        }

        if (recipients.Count == 0)
        {
            return;
        }

        using var mail = new MailMessage
        {
            From = new MailAddress(smtp.FromAddress),
            Subject = $"[{alert.Severity}] {alert.Title}",
            Body = $"{alert.Message}\n\nEvent: {alert.EventType}\nWorkflowId: {alert.WorkflowId}\nRunId: {alert.WorkflowRunId}\nTime (UTC): {alert.CreatedAtUtc:O}",
            IsBodyHtml = false
        };

        foreach (var r in recipients)
        {
            mail.To.Add(r);
        }

        using var client = new SmtpClient(smtp.Host, smtp.Port)
        {
            EnableSsl = smtp.EnableSsl
        };

        if (!string.IsNullOrWhiteSpace(smtp.Username))
        {
            client.Credentials = new NetworkCredential(smtp.Username, smtp.Password ?? string.Empty);
        }

        await client.SendMailAsync(mail, ct);
    }
}
