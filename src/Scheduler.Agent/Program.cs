using NLog;
using NLog.Extensions.Logging;
using Scheduler.Agent.Options;
using Scheduler.Agent.Services;
using Scheduler.Agent.Storage;
using Scheduler.Executors.Cloud;
using Scheduler.Executors.Core;
using Scheduler.Executors.Crypto;
using Scheduler.Executors.Database;
using Scheduler.Executors.Etl;
using Scheduler.Executors.Languages;
using Scheduler.Executors.Rest;
using Scheduler.Executors.Rules;
using Scheduler.Executors.Scripts;
using Scheduler.Executors.Transfer;
using Scheduler.Shared.Logging;

NLogBootstrap.EnsureLogDirectory();
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Information);
builder.Logging.AddNLog();
NLogBootstrap.ConfigureOpenObserveAndRetention("Scheduler.Agent");

if (OperatingSystem.IsWindows())
{
    builder.Services.AddWindowsService(o => o.ServiceName = "SchedulerAgent");
}
else if (OperatingSystem.IsLinux())
{
    builder.Services.AddSystemd();
}

builder.Services.AddOptions<AgentOptions>()
    .Bind(builder.Configuration.GetSection(AgentOptions.SectionName))
    .ValidateOnStart();

builder.Services.AddSingleton(sp =>
{
    var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentOptions>>().Value;
    var dbPath = Path.Combine(opts.DataDirectory, "agent-state.db");
    return new AgentLocalStore(dbPath);
});

builder.Services.AddSingleton<AgentCapabilityDetector>();
builder.Services.AddSingleton<EnvironmentProvisioner>();

// Register all built-in step executors
builder.Services.AddSingleton<IStepExecutor, EchoStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, WaitStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, WindowsScriptExecutor>();
builder.Services.AddSingleton<IStepExecutor, LinuxScriptExecutor>();
builder.Services.AddSingleton<IStepExecutor, PythonStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, NodeStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, CSharpStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, DatabaseStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, TransferStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, AwsLambdaStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, AwsSqsStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, AzureServiceBusStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, ZipExtractStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, PgpStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, RestApiStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, EtlStepExecutor>();
builder.Services.AddSingleton<IStepExecutor, RulesStepExecutor>();
builder.Services.AddSingleton<StepExecutorRegistry>();

builder.Services.AddHttpClient<IManagerApiClient, ManagerApiClient>((sp, client) =>
{
    var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentOptions>>().Value;
    client.BaseAddress = new Uri(opts.ManagerBaseUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddSingleton<OutboxReplayService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboxReplayService>());
builder.Services.AddSingleton<StepExecutionCoordinator>();
builder.Services.AddHostedService<NatsAgentWorker>();

var host = builder.Build();
host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.Register(LogManager.Flush);
await host.RunAsync();
