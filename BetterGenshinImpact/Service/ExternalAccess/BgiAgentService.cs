using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Pulonia.Models;
using BetterGenshinImpact.Pulonia.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BetterGenshinImpact.Service.ExternalAccess;

/// <summary>通过现有应用服务为 CLI 提供计划、运行和实时功能设置。</summary>
public sealed class BgiAgentService(
    IPuloniaTaskService tasks, PuloniaTaskStore store, PuloniaTaskCreationService creation, AllConfig config)
{
    /// <summary>对外提供的实时功能开关，使用和界面相同的可观察配置属性。</summary>
    private static readonly Setting[] Settings =
    [
        new("auto-pick", "自动拾取", c => c.AutoPickConfig.Enabled, (c, v) => c.AutoPickConfig.Enabled = v),
        new("auto-skip", "自动剧情", c => c.AutoSkipConfig.Enabled, (c, v) => c.AutoSkipConfig.Enabled = v),
        new("quick-teleport", "快速传送", c => c.QuickTeleportConfig.Enabled, (c, v) => c.QuickTeleportConfig.Enabled = v)
    ];

    /// <summary>列出可用于新计划的内置任务及其机器可读参数契约。</summary>
    public object ListTaskTypes() => tasks.Definitions.Where(task => task.IsSoloTask).Select(task => new
    {
        task.TaskType, task.DisplayName, task.Description, task.RequiresGameSession,
        DefaultParameters = ToJsonElement(task.DefaultParameters),
        ParameterSchema = ToJsonElement(task.ParameterSchema)
    }).ToArray();

    /// <summary>按应用内顺序列出已保存的计划，使用稳定 ID 和修订号标识。</summary>
    public async Task<object> ListPlansAsync(CancellationToken ct)
    {
        var result = await store.ListPlansWithFailuresAsync(ct).ConfigureAwait(false);
        return new
        {
            Plans = result.Items.Select(DescribePlan).ToArray(),
            UnreadableFiles = result.Failures.Select(failure => new
            {
                PlanId = failure.Id, FileName = Path.GetFileName(failure.Path)
            }).ToArray()
        };
    }

    /// <summary>按输入顺序校验并创建内置任务，全部通过后一次保存计划。</summary>
    public async Task<object> CreatePlanAsync(PlanInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Name) || input.Tasks is not { Length: > 0 })
            throw new ArgumentException("请提供计划名称和至少一个任务。");

        var plan = new PuloniaTaskPlan { Name = input.Name.Trim() };
        foreach (var item in input.Tasks)
        {
            ct.ThrowIfCancellationRequested();
            if (item is null)
                throw new ArgumentException("任务列表不能包含空项。");
            var definition = tasks.Definitions.FirstOrDefault(task => task.IsSoloTask && task.TaskType == item.TaskType)
                ?? throw new ArgumentException($"未知的内置任务类型：{item.TaskType}。请先查询任务能力。");
            var node = await creation.BuildAsync(new PuloniaTaskCreationRequest
            {
                Name = string.IsNullOrWhiteSpace(item.Name) ? definition.DisplayName : item.Name.Trim(),
                Definition = definition,
                Overrides = ReadParameters(item.Parameters)
            }).ConfigureAwait(false);
            plan.RootTask.Children.Add(node);
        }

        return DescribePlan(await store.SavePlanAsync(plan, ct).ConfigureAwait(false));
    }

    /// <summary>使用 Pulonia 的运行预览返回执行顺序、预计跳过项和入口计划修订号。</summary>
    public async Task<object> PreviewPlanAsync(string planId, CancellationToken ct)
    {
        var preview = await tasks.PreviewAsync(new PuloniaTaskRequest { PlanId = planId, Source = "agent-cli" }, ct: ct)
            .ConfigureAwait(false);
        return new
        {
            PlanId = planId, preview.PlanRevision, preview.PlanName, preview.AccountId, preview.AccountName,
            preview.AccountNotice, preview.PreparedAt, preview.ExecuteCount, preview.CooldownSkipCount, preview.UnmatchedCount,
            Items = preview.Items.Select(item => new
            {
                item.TaskAddress, item.Name, item.TaskType, Outcome = item.Outcome.ToString(),
                CooldownState = item.Cooldown?.State.ToString(), NextEligibleAt = item.Cooldown?.NextEligibleAt,
                item.RepeatedTaskName
            }).ToArray()
        };
    }

    /// <summary>仅在入口修订仍匹配时提交运行，由 Pulonia 固定快照并放入主实例队列。</summary>
    public async Task<object> StartRunAsync(string planId, long revision, CancellationToken ct)
    {
        if (revision < 1)
            throw new ArgumentException("请使用已保存计划的修订号。");
        var runId = await tasks.EnqueueAsync(new PuloniaTaskRequest { PlanId = planId, Source = "agent-cli" }, ct, revision)
            .ConfigureAwait(false);
        return new { RunId = runId };
    }

    /// <summary>返回最近 50 次运行，供查询结果以及请求超时后核对提交状态。</summary>
    public async Task<object> ListRunsAsync(CancellationToken ct)
        => (await tasks.ListRunsAsync(ct).ConfigureAwait(false)).Take(50).Select(DescribeRun).ToArray();

    /// <summary>按运行 ID 查询当前状态或终态。</summary>
    public async Task<object> GetRunAsync(string runId, CancellationToken ct)
        => DescribeRun(await tasks.GetRunAsync(runId, ct).ConfigureAwait(false));

    /// <summary>请求取消并返回最新状态；执行器可能仍在收尾。</summary>
    public async Task<object> CancelRunAsync(string runId, CancellationToken ct)
    {
        await tasks.RequestCancelAsync(runId, ct).ConfigureAwait(false);
        return await GetRunAsync(runId, ct).ConfigureAwait(false);
    }

    /// <summary>列出 CLI 可读写的设置及其当前值。</summary>
    public Task<object> ListSettingsAsync(CancellationToken ct)
        => OnUiThreadAsync<object>(() => Settings.Select(setting => DescribeSetting(setting)).ToArray(), ct);

    /// <summary>读取或修改单个开关，由已有配置监听器登记保存，并和界面操作在同一线程执行。</summary>
    public Task<object> AccessSettingAsync(string key, bool? value, CancellationToken ct)
    {
        var setting = Array.Find(Settings, setting => setting.Key == key)
            ?? throw new KeyNotFoundException($"未知设置：{key}。请先列出可用设置。");
        return OnUiThreadAsync(() =>
        {
            if (value is { } enabled)
                setting.Write(config, enabled);
            return DescribeSetting(setting);
        }, ct);
    }

    /// <summary>将 JSON 对象转换为 Pulonia 参数，保留日期格式的字符串和显式空值。</summary>
    private static JObject ReadParameters(JsonElement parameters)
    {
        if (parameters.ValueKind == JsonValueKind.Undefined)
            return new JObject();
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("任务的 parameters 必须是 JSON 对象。");
        using var text = new StringReader(parameters.GetRawText());
        using var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None };
        return JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
    }

    /// <summary>把 Pulonia 的 Newtonsoft.Json 模型转换为 HTTP 使用的 JSON 值。</summary>
    private static JsonElement ToJsonElement(JObject value) => JsonSerializer.Deserialize<JsonElement>(value.ToString(Formatting.None));

    /// <summary>返回计划摘要，避免暴露现有脚本的参数内容。</summary>
    private static object DescribePlan(PuloniaTaskPlan plan)
        => new { plan.Id, plan.Name, plan.Description, plan.Revision, Purpose = plan.Purpose.ToString() };

    /// <summary>返回运行摘要，供轮询使用。</summary>
    private static object DescribeRun(PuloniaTaskRunView run) => new
    {
        run.RunId, run.PlanId, run.PlanName, run.Source, run.Instance, Status = run.Status.ToString(),
        run.Message, run.CurrentTaskAddress, run.SubmittedAt, run.StartedAt, run.FinishedAt
    };

    /// <summary>返回开关说明及生效值。</summary>
    private object DescribeSetting(Setting setting) => new { setting.Key, setting.Description, Value = setting.Read(config) };

    /// <summary>让设置读写与 WPF 绑定和配置快照位于同一线程。</summary>
    private static Task<T> OnUiThreadAsync<T>(Func<T> action, CancellationToken ct)
        => Application.Current.Dispatcher.InvokeAsync(action, DispatcherPriority.Normal, ct).Task;

    /// <summary>可由 CLI 修改的配置映射。</summary>
    /// <param name="Key">命令中使用的稳定标识。</param>
    /// <param name="Description">功能显示名称。</param>
    /// <param name="Read">读取配置属性。</param>
    /// <param name="Write">更新同一配置属性。</param>
    private sealed record Setting(string Key, string Description, Func<AllConfig, bool> Read, Action<AllConfig, bool> Write);

    /// <summary>新计划的名称及按执行顺序排列的任务。</summary>
    /// <param name="Name">计划显示名称。</param>
    /// <param name="Tasks">按执行顺序排列的任务。</param>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record PlanInput(string? Name, TaskInput?[]? Tasks);

    /// <summary>内置任务类型、可选显示名称和显式参数。</summary>
    /// <param name="TaskType">任务定义中的类型标识。</param>
    /// <param name="Name">可选的节点显示名称，省略时采用任务定义的名称。</param>
    /// <param name="Parameters">显式参数覆盖，省略时采用任务默认值。</param>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record TaskInput(string? TaskType, string? Name, JsonElement Parameters);
}
