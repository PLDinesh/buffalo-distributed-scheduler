using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

var configPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".scheduler-cli.json");

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    PrintHelp();
    return 0;
}

try
{
    return args[0].ToLowerInvariant() switch
    {
        "login" => await HandleLoginAsync(args[1..]),
        "workflows" => await HandleWorkflowsAsync(args[1..]),
        "runs" => await HandleRunsAsync(args[1..]),
        "agents" => await HandleAgentsAsync(args[1..]),
        _ => UnknownCommand(args[0])
    };
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}

static void PrintHelp()
{
    Console.WriteLine("""
        scheduler-cli — Distributed Job Scheduler CLI

        Commands:
          login --url <url> --user <u> --password <p>
          workflows list
          workflows export <file>
          workflows import <file>
          runs trigger <workflowId> [--param k=v ...]
          runs status <runId>
          runs cancel <runId>
          runs logs <runId> <stepRunId>
          agents list
          agents drain <agentId>
          agents activate <agentId>
        """);
}

static int UnknownCommand(string cmd)
{
    Console.Error.WriteLine($"Unknown command '{cmd}'. Run with --help for usage.");
    return 2;
}

async Task<int> HandleLoginAsync(string[] rest)
{
    var url = GetOption(rest, "--url") ?? "http://localhost:5000";
    var user = GetOption(rest, "--user") ?? throw new ArgumentException("--user is required.");
    var password = GetOption(rest, "--password") ?? throw new ArgumentException("--password is required.");

    using var http = new HttpClient { BaseAddress = new Uri(url.TrimEnd('/') + "/") };
    var payload = JsonSerializer.Serialize(new { username = user, password, provider = "Local" });
    using var resp = await http.PostAsync("api/auth/login", new StringContent(payload, Encoding.UTF8, "application/json"));
    var body = await resp.Content.ReadAsStringAsync();
    if (!resp.IsSuccessStatusCode)
    {
        Console.Error.WriteLine($"Login failed ({(int)resp.StatusCode}): {body}");
        return 1;
    }

    using var doc = JsonDocument.Parse(body);
    var token = doc.RootElement.GetProperty("token").GetString() ?? throw new InvalidOperationException("No token returned.");
    await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new CliConfig(url.TrimEnd('/'), token)));
    Console.WriteLine($"Logged in to {url}. Credentials saved to {configPath}.");
    return 0;
}

async Task<int> HandleWorkflowsAsync(string[] rest)
{
    if (rest.Length == 0) return UnknownCommand("workflows");
    using var http = await CreateAuthorizedClientAsync();

    switch (rest[0].ToLowerInvariant())
    {
        case "list":
            Console.WriteLine(await GetStringCheckedAsync(http, "api/workflows"));
            return 0;
        case "export":
            if (rest.Length < 2) throw new ArgumentException("Usage: workflows export <file>");
            var exported = await GetStringCheckedAsync(http, "api/workflows/export");
            await File.WriteAllTextAsync(rest[1], exported);
            Console.WriteLine($"Exported workflows to {rest[1]}.");
            return 0;
        case "import":
            if (rest.Length < 2) throw new ArgumentException("Usage: workflows import <file>");
            var json = await File.ReadAllTextAsync(rest[1]);
            Console.WriteLine(await PostJsonCheckedAsync(http, "api/workflows/import", json));
            return 0;
        default:
            return UnknownCommand($"workflows {rest[0]}");
    }
}

async Task<int> HandleRunsAsync(string[] rest)
{
    if (rest.Length == 0) return UnknownCommand("runs");
    using var http = await CreateAuthorizedClientAsync();

    switch (rest[0].ToLowerInvariant())
    {
        case "trigger":
            if (rest.Length < 2) throw new ArgumentException("Usage: runs trigger <workflowId> [--param k=v ...]");
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 2; i < rest.Length - 1; i++)
            {
                if (rest[i] == "--param")
                {
                    var kv = rest[++i].Split('=', 2);
                    if (kv.Length == 2) parameters[kv[0]] = kv[1];
                }
            }

            var body = JsonSerializer.Serialize(new { triggeredBy = "scheduler-cli", parameters });
            Console.WriteLine(await PostJsonCheckedAsync(http, $"api/workflows/{rest[1]}/runs", body));
            return 0;
        case "status":
            if (rest.Length < 2) throw new ArgumentException("Usage: runs status <runId>");
            Console.WriteLine(await GetStringCheckedAsync(http, $"api/runs/{rest[1]}"));
            return 0;
        case "cancel":
            if (rest.Length < 2) throw new ArgumentException("Usage: runs cancel <runId>");
            Console.WriteLine(await PostJsonCheckedAsync(http, $"api/runs/{rest[1]}/cancel", "{}"));
            return 0;
        case "logs":
            if (rest.Length < 3) throw new ArgumentException("Usage: runs logs <runId> <stepRunId>");
            Console.WriteLine(await GetStringCheckedAsync(http, $"api/runs/{rest[1]}/steps/{rest[2]}/logs"));
            return 0;
        default:
            return UnknownCommand($"runs {rest[0]}");
    }
}

async Task<int> HandleAgentsAsync(string[] rest)
{
    if (rest.Length == 0) return UnknownCommand("agents");
    using var http = await CreateAuthorizedClientAsync();

    switch (rest[0].ToLowerInvariant())
    {
        case "list":
            Console.WriteLine(await GetStringCheckedAsync(http, "api/agents"));
            return 0;
        case "drain":
            if (rest.Length < 2) throw new ArgumentException("Usage: agents drain <agentId>");
            Console.WriteLine(await PostJsonCheckedAsync(http, $"api/agents/{rest[1]}/drain", "{}"));
            return 0;
        case "activate":
            if (rest.Length < 2) throw new ArgumentException("Usage: agents activate <agentId>");
            Console.WriteLine(await PostJsonCheckedAsync(http, $"api/agents/{rest[1]}/activate", "{}"));
            return 0;
        default:
            return UnknownCommand($"agents {rest[0]}");
    }
}

async Task<HttpClient> CreateAuthorizedClientAsync()
{
    if (!File.Exists(configPath))
    {
        throw new InvalidOperationException($"Not logged in. Run 'scheduler-cli login' first (expected {configPath}).");
    }

    var cfg = JsonSerializer.Deserialize<CliConfig>(await File.ReadAllTextAsync(configPath))
              ?? throw new InvalidOperationException("Invalid CLI configuration file.");

    var http = new HttpClient { BaseAddress = new Uri(cfg.Url.TrimEnd('/') + "/") };
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", cfg.Token);
    return http;
}

static async Task<string> GetStringCheckedAsync(HttpClient http, string path)
{
    using var resp = await http.GetAsync(path);
    var body = await resp.Content.ReadAsStringAsync();
    if (!resp.IsSuccessStatusCode)
    {
        throw new HttpRequestException($"GET {path} failed ({(int)resp.StatusCode}): {body}");
    }

    return body;
}

static async Task<string> PostJsonCheckedAsync(HttpClient http, string path, string json)
{
    using var resp = await http.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));
    var body = await resp.Content.ReadAsStringAsync();
    if (!resp.IsSuccessStatusCode)
    {
        throw new HttpRequestException($"POST {path} failed ({(int)resp.StatusCode}): {body}");
    }

    return body;
}

static string? GetOption(string[] args, string flag)
{
    for (var i = 0; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
        {
            return args[i + 1];
        }
    }

    return null;
}

sealed record CliConfig(string Url, string Token);
