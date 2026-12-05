using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace BetterGenshinImpact.Cli;

/// <summary>面向本机 Agent 和终端用户的 BetterGI HTTP 客户端。</summary>
internal static class Program
{
    /// <summary>显示命令和接受的参数，无需连接 BetterGI。</summary>
    private const string Help = """
        bettergi-cli <command>

          health | version
          tasks list
          plans list | create <file.json> | preview <plan-id>
          runs list | start <plan-id> <plan-revision> | status <run-id> | cancel <run-id>
          settings list | get <key> | set <key> <true|false>

        在 BetterGI 软件设置中启用 Agent CLI 并重启。
        环境变量 BETTERGI_TOKEN 提供访问令牌，BETTERGI_PORT 默认 30648。
        计划文件格式为 {"name":"计划名称","tasks":[{"taskType":"从 tasks list 取得的类型","parameters":{}}]}。
        运行前先用 plans preview 取得 planRevision。runs start 返回 runId，用于查询和取消。
        命令成功时标准输出为 JSON，失败时标准错误为 JSON。
        """;

    /// <summary>解析命令、发送一次请求，并以退出码区分输入、连接和服务端错误。</summary>
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is [] or ["--help" or "-h" or "help"])
        {
            Console.WriteLine(Help);
            return 0;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        try
        {
            using var request = await BuildRequestAsync(args, cancellation.Token);
            var token = Environment.GetEnvironmentVariable("BETTERGI_TOKEN")?.Trim();
            if (string.IsNullOrWhiteSpace(token) || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
                return Fail(2, "invalid_token", "请在环境变量 BETTERGI_TOKEN 中设置 BetterGI 的访问令牌。");
            var portText = Environment.GetEnvironmentVariable("BETTERGI_PORT") ?? "30648";
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1024 or > 65535)
                return Fail(2, "invalid_port", "BETTERGI_PORT 必须是 1024 到 65535 之间的整数。");

            // 令牌只发送至本机回环地址，跳过系统代理和 HTTP 重定向。
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
            using var client = new HttpClient(handler)
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(60)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request, cancellation.Token);
            var body = await response.Content.ReadAsStringAsync(cancellation.Token);
            if (!response.IsSuccessStatusCode)
                return ReportHttpError(response.StatusCode, body);

            using var json = JsonDocument.Parse(body);
            Console.WriteLine(JsonSerializer.Serialize(json.RootElement));
            return 0;
        }
        catch (ArgumentException ex)
        {
            return Fail(2, "invalid_input", ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(2, "file_error", ex.Message);
        }
        catch (JsonException)
        {
            return Fail(4, "invalid_response", "BetterGI 返回了无效的 JSON。");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return Fail(130, "cancelled", "CLI 请求已中断。若提交了运行，请用 runs list 核对。");
        }
        catch (OperationCanceledException)
        {
            return Fail(3, "timeout", "请求超时。若创建了计划或提交了运行，请先查询再决定是否重试。");
        }
        catch (HttpRequestException)
        {
            return Fail(3, "connection_failed", "无法连接 BetterGI。请检查主实例、Agent CLI 开关和 BETTERGI_PORT。");
        }
    }

    /// <summary>根据固定命令构建请求。创建计划时读取 JSON 文件，免去终端里的引号转义。</summary>
    private static async Task<HttpRequestMessage> BuildRequestAsync(string[] args, CancellationToken ct)
    {
        const string api = "/api/v1";
        const string agent = api + "/agent";
        return args switch
        {
            ["health" or "version"] => new(HttpMethod.Get, $"{api}/{args[0]}"),
            ["tasks", "list"] => new(HttpMethod.Get, $"{agent}/tasks"),
            ["plans", "list"] => new(HttpMethod.Get, $"{agent}/plans"),
            ["plans", "create", var file] => new(HttpMethod.Post, $"{agent}/plans") { Content = await ReadPlanAsync(file, ct) },
            ["plans", "preview", var planId] => new(HttpMethod.Get, $"{agent}/plans/{Id(planId)}/preview"),
            ["runs", "list"] => new(HttpMethod.Get, $"{agent}/runs"),
            ["runs", "start", var planId, var revision] when long.TryParse(revision, NumberStyles.None,
                CultureInfo.InvariantCulture, out var number) && number > 0
                => new(HttpMethod.Post, $"{agent}/plans/{Id(planId)}/runs") { Content = JsonContent.Create(new { PlanRevision = number }) },
            ["runs", "status", var runId] => new(HttpMethod.Get, $"{agent}/runs/{Id(runId)}"),
            ["runs", "cancel", var runId] => new(HttpMethod.Post, $"{agent}/runs/{Id(runId)}/cancel"),
            ["settings", "list"] => new(HttpMethod.Get, $"{agent}/settings"),
            ["settings", "get", var key] => new(HttpMethod.Get, $"{agent}/settings/{Id(key)}"),
            ["settings", "set", var key, var value] when value is "true" or "false"
                => new(HttpMethod.Put, $"{agent}/settings/{Id(key)}") { Content = JsonContent.Create(new { Value = value == "true" }) },
            _ => throw new ArgumentException("未知命令或参数无效。请运行 bettergi-cli --help。")
        };
    }

    /// <summary>在发出请求前校验计划文件是合法的 JSON 对象。</summary>
    private static async Task<JsonContent> ReadPlanAsync(string file, CancellationToken ct)
    {
        var text = await File.ReadAllTextAsync(file, ct);
        try
        {
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("计划文件的根元素必须是 JSON 对象。");
            return JsonContent.Create(json.RootElement.Clone());
        }
        catch (JsonException)
        {
            throw new ArgumentException("计划文件包含无效的 JSON。");
        }
    }

    /// <summary>确认调用方提供的 ID 可以安全用作单个 URL 路径段。</summary>
    private static string Id(string value)
    {
        if (value.Length == 0 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new ArgumentException("ID 和设置键只能包含字母、数字、下划线或短横线。");
        return value;
    }

    /// <summary>保留服务端的业务错误码，并为鉴权和路由失效提供可操作的提示。</summary>
    private static int ReportHttpError(HttpStatusCode status, string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String && root.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String)
                return Fail(4, error.GetString()!, message.GetString()!, (int)status);
        }
        catch (JsonException)
        {
            // 鉴权和无匹配路由可以返回空正文。
        }
        return status switch
        {
            HttpStatusCode.Unauthorized => Fail(4, "unauthorized", "访问令牌无效。请检查 BETTERGI_TOKEN。", (int)status),
            HttpStatusCode.NotFound => Fail(4, "endpoint_unavailable", "端点不可用。请确认已启用 Agent CLI 并重启 BetterGI。", (int)status),
            _ => Fail(4, "http_error", $"BetterGI 返回 HTTP {(int)status}。", (int)status)
        };
    }

    /// <summary>只向标准错误写出失败 JSON，并返回对应的进程退出码。</summary>
    private static int Fail(int exitCode, string error, string message, int? status = null)
    {
        Console.Error.WriteLine(JsonSerializer.Serialize(new { error, message, status }));
        return exitCode;
    }
}
