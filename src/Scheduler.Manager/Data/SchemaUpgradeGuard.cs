using System.Data;
using Microsoft.EntityFrameworkCore;

namespace Scheduler.Manager.Data;

public static class SchemaUpgradeGuard
{
    public const string UpgradeDdl = """
            CREATE TABLE IF NOT EXISTS "AgentEnvironments" (
                "Id" uuid PRIMARY KEY,
                "AgentId" uuid NOT NULL,
                "AgentName" text NOT NULL,
                "Name" text NOT NULL,
                "DisplayName" text NOT NULL,
                "Runtime" text NOT NULL,
                "Version" text NULL,
                "WorkspacePath" text NOT NULL,
                "Status" text NOT NULL,
                "DiagnosticsJson" text NOT NULL,
                "CreatedAtUtc" timestamp with time zone NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_AgentEnvironments_AgentId_Name" ON "AgentEnvironments" ("AgentId", "Name");

            ALTER TABLE "Agents" ADD COLUMN IF NOT EXISTS "MaxConcurrentSteps" integer NOT NULL DEFAULT 4;
            ALTER TABLE "Agents" ADD COLUMN IF NOT EXISTS "ActiveSteps" integer NOT NULL DEFAULT 0;

            ALTER TABLE "Workflows" ADD COLUMN IF NOT EXISTS "IsHeld" boolean NOT NULL DEFAULT false;
            ALTER TABLE "Workflows" ADD COLUMN IF NOT EXISTS "SlaDeadlineTime" text NULL;
            ALTER TABLE "Workflows" ADD COLUMN IF NOT EXISTS "SlaTimeZoneId" text NOT NULL DEFAULT 'UTC';
            ALTER TABLE "Workflows" ADD COLUMN IF NOT EXISTS "SlaMaxDurationMinutes" integer NULL;
            ALTER TABLE "Workflows" ADD COLUMN IF NOT EXISTS "SlaWarningPercent" integer NOT NULL DEFAULT 80;
            ALTER TABLE "Workflows" ADD COLUMN IF NOT EXISTS "FolderPath" text NOT NULL DEFAULT '/';
            ALTER TABLE "Workflows" ADD COLUMN IF NOT EXISTS "TagsJson" text NOT NULL DEFAULT '[]';
            ALTER TABLE "Workflows" ADD COLUMN IF NOT EXISTS "IsArchived" boolean NOT NULL DEFAULT false;
            ALTER TABLE "Workflows" ADD COLUMN IF NOT EXISTS "DeletedAtUtc" timestamp with time zone NULL;

            ALTER TABLE "WorkflowSteps" ADD COLUMN IF NOT EXISTS "IsSoftDisabled" boolean NOT NULL DEFAULT false;
            ALTER TABLE "WorkflowSteps" ADD COLUMN IF NOT EXISTS "Priority" integer NOT NULL DEFAULT 50;
            ALTER TABLE "WorkflowSteps" ADD COLUMN IF NOT EXISTS "RequiredResourcesJson" text NOT NULL DEFAULT '{}';
            ALTER TABLE "WorkflowSteps" ADD COLUMN IF NOT EXISTS "SuccessExitCodes" text NULL;
            ALTER TABLE "WorkflowSteps" ADD COLUMN IF NOT EXISTS "LogMatchPattern" text NULL;
            ALTER TABLE "WorkflowSteps" ADD COLUMN IF NOT EXISTS "LogMatchIndicatesFailure" boolean NOT NULL DEFAULT false;
            ALTER TABLE "WorkflowSteps" ADD COLUMN IF NOT EXISTS "PreconditionExpression" text NULL;

            ALTER TABLE "WorkflowSchedules" ADD COLUMN IF NOT EXISTS "RunLastMissed" boolean NOT NULL DEFAULT false;

            ALTER TABLE "WorkflowRuns" ADD COLUMN IF NOT EXISTS "SlaDeadlineUtc" timestamp with time zone NULL;
            ALTER TABLE "WorkflowRuns" ADD COLUMN IF NOT EXISTS "SlaStatus" text NOT NULL DEFAULT 'None';
            ALTER TABLE "WorkflowRuns" ADD COLUMN IF NOT EXISTS "ParentRunId" uuid NULL;
            ALTER TABLE "WorkflowRuns" ADD COLUMN IF NOT EXISTS "ParentStepRunId" uuid NULL;
            ALTER TABLE "WorkflowRuns" ADD COLUMN IF NOT EXISTS "NestingDepth" integer NOT NULL DEFAULT 0;

            ALTER TABLE "StepRuns" ADD COLUMN IF NOT EXISTS "Priority" integer NOT NULL DEFAULT 50;
            ALTER TABLE "StepRuns" ADD COLUMN IF NOT EXISTS "AssignedQueue" text NULL;
            ALTER TABLE "StepRuns" ADD COLUMN IF NOT EXISTS "NextRetryAtUtc" timestamp with time zone NULL;

            CREATE TABLE IF NOT EXISTS "AlertRules" (
                "Id" uuid PRIMARY KEY,
                "Name" varchar(128) NOT NULL,
                "WorkflowId" uuid NULL,
                "EventType" varchar(64) NOT NULL,
                "ChannelType" varchar(32) NOT NULL,
                "TargetConfigJson" text NOT NULL DEFAULT '{}',
                "IsEnabled" boolean NOT NULL DEFAULT true,
                "CreatedAtUtc" timestamp with time zone NOT NULL
            );

            CREATE TABLE IF NOT EXISTS "AlertInstances" (
                "Id" uuid PRIMARY KEY,
                "AlertRuleId" uuid NULL,
                "WorkflowId" uuid NULL,
                "WorkflowRunId" uuid NULL,
                "StepRunId" uuid NULL,
                "AgentId" uuid NULL,
                "EventType" varchar(64) NOT NULL,
                "Severity" varchar(32) NOT NULL,
                "Status" varchar(32) NOT NULL,
                "Title" text NOT NULL,
                "Message" text NOT NULL,
                "AcknowledgedBy" text NULL,
                "AcknowledgedAtUtc" timestamp with time zone NULL,
                "ResolvedBy" text NULL,
                "ResolvedAtUtc" timestamp with time zone NULL,
                "CreatedAtUtc" timestamp with time zone NOT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_AlertInstances_Status_CreatedAtUtc" ON "AlertInstances" ("Status", "CreatedAtUtc");

            CREATE TABLE IF NOT EXISTS "ExecutionQueues" (
                "Id" uuid PRIMARY KEY,
                "Name" varchar(128) NOT NULL,
                "Description" text NOT NULL DEFAULT '',
                "State" varchar(32) NOT NULL DEFAULT 'Active',
                "MaxConcurrency" integer NOT NULL DEFAULT 10,
                "DispatchStrategy" varchar(32) NOT NULL DEFAULT 'RoundRobin',
                "CreatedAtUtc" timestamp with time zone NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_ExecutionQueues_Name" ON "ExecutionQueues" ("Name");

            CREATE TABLE IF NOT EXISTS "ResourceLocks" (
                "Id" uuid PRIMARY KEY,
                "Name" varchar(128) NOT NULL,
                "Description" text NOT NULL DEFAULT '',
                "TotalUnits" integer NOT NULL DEFAULT 1,
                "CreatedAtUtc" timestamp with time zone NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_ResourceLocks_Name" ON "ResourceLocks" ("Name");

            CREATE TABLE IF NOT EXISTS "ResourceAllocations" (
                "Id" uuid PRIMARY KEY,
                "ResourceLockId" uuid NOT NULL REFERENCES "ResourceLocks" ("Id") ON DELETE CASCADE,
                "WorkflowRunId" uuid NOT NULL,
                "StepRunId" uuid NOT NULL,
                "Units" integer NOT NULL DEFAULT 1,
                "AllocatedAtUtc" timestamp with time zone NOT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_ResourceAllocations_StepRunId" ON "ResourceAllocations" ("StepRunId");
            """;

    public static async Task EnsureSchemaAsync(SchedulerDbContext db, CancellationToken ct = default)
    {
        if (!db.Database.IsRelational())
        {
            return;
        }

        // Execute directly on DbCommand instead of ExecuteSqlRawAsync so literal '{}' JSON defaults
        // are not parsed as string.Format placeholders.
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await db.Database.OpenConnectionAsync(ct);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = UpgradeDdl;
            await command.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            if (shouldClose)
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }
}
