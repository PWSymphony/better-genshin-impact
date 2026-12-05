using BetterGenshinImpact.Pulonia.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;

namespace BetterGenshinImpact.Service.ExternalAccess;

/// <summary>将 CLI 请求映射到 BetterGI 的应用能力。</summary>
internal static class BgiAgentEndpoints
{
    /// <summary>注册依赖宿主 Bearer 鉴权的 CLI 端点，并把业务错误转成 JSON 响应。</summary>
    public static void Map(RouteGroupBuilder group, BgiAgentService service)
    {
        group.AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context).ConfigureAwait(false);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Json(new { Error = "not_found", ex.Message }, statusCode: StatusCodes.Status404NotFound);
            }
            catch (Exception ex) when (ex is PuloniaTaskValidationException or ArgumentException or FormatException or JsonReaderException)
            {
                return Results.BadRequest(new { Error = "invalid_input", ex.Message });
            }
        });

        group.MapGet("/tasks", () => Results.Ok(service.ListTaskTypes()));
        group.MapGet("/plans", async (CancellationToken ct) => Results.Ok(await service.ListPlansAsync(ct)));
        group.MapPost("/plans", async (BgiAgentService.PlanInput input, CancellationToken ct) =>
            Results.Json(await service.CreatePlanAsync(input, ct), statusCode: StatusCodes.Status201Created));
        group.MapGet("/plans/{planId}/preview", async (string planId, CancellationToken ct) =>
            Results.Ok(await service.PreviewPlanAsync(planId, ct)));

        group.MapGet("/runs", async (CancellationToken ct) => Results.Ok(await service.ListRunsAsync(ct)));
        group.MapPost("/plans/{planId}/runs", async (string planId, RunInput input, CancellationToken ct) =>
        {
            try
            {
                return Results.Accepted(value: await service.StartRunAsync(planId, input.PlanRevision, ct));
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { Error = "run_conflict", ex.Message });
            }
        });
        group.MapGet("/runs/{runId}", async (string runId, CancellationToken ct) =>
            Results.Ok(await service.GetRunAsync(runId, ct)));
        group.MapPost("/runs/{runId}/cancel", async (string runId, CancellationToken ct) =>
            Results.Ok(await service.CancelRunAsync(runId, ct)));

        group.MapGet("/settings", async (CancellationToken ct) => Results.Ok(await service.ListSettingsAsync(ct)));
        group.MapGet("/settings/{key}", async (string key, CancellationToken ct) =>
            Results.Ok(await service.AccessSettingAsync(key, null, ct)));
        group.MapPut("/settings/{key}", async (string key, SettingInput input, CancellationToken ct) =>
            Results.Ok(await service.AccessSettingAsync(key,
                input.Value ?? throw new ArgumentException("请提供布尔值 value。"), ct)));
    }

    /// <summary>启动时需匹配的入口计划修订号。</summary>
    /// <param name="PlanRevision">预览结果中的入口计划修订号。</param>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RunInput(long PlanRevision);

    /// <summary>设置开关的新值。</summary>
    /// <param name="Value">开关目标值。</param>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record SettingInput(bool? Value);
}
