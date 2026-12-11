using System.Net.Http.Json;
using Atm360.Api.Contracts;
using Atm360.OperationsAnalytics;

namespace Atm360.Dashboard.Core.Api;

/// <summary>The remote operations calls (Phase 17J). Separate from <see cref="IDashboardApi"/> so a server or test double without operations still works.</summary>
public interface IOperationsApi
{
    Task<ApiResult<IReadOnlyList<CommandTypeDto>>> GetCatalogueAsync(CancellationToken ct);

    Task<ApiResult<IReadOnlyList<CommandDto>>> ListCommandsAsync(string? terminalId, string? state, int take, CancellationToken ct);

    Task<ApiResult<CommandDto>> SubmitCommandAsync(SubmitCommandRequest request, CancellationToken ct);

    Task<ApiResult<CommandDto>> ApproveCommandAsync(Guid id, string? comment, CancellationToken ct);

    Task<ApiResult<CommandDto>> CancelCommandAsync(Guid id, string? reason, CancellationToken ct);

    Task<ApiResult<OperationsAnalyticsReport>> GetAnalyticsAsync(int days, CancellationToken ct);
}

public sealed partial class DashboardApiClient
{
    public async Task<ApiResult<IReadOnlyList<CommandTypeDto>>> GetCatalogueAsync(CancellationToken ct) =>
        Map(await Get<List<CommandTypeDto>>("api/v1/operations/catalogue", ct), v => (IReadOnlyList<CommandTypeDto>)v);

    public async Task<ApiResult<IReadOnlyList<CommandDto>>> ListCommandsAsync(string? terminalId, string? state, int take, CancellationToken ct) =>
        Map(await Get<List<CommandDto>>("api/v1/operations/commands" + Qs(("terminalId", terminalId), ("state", state), ("take", take.ToString())), ct), v => (IReadOnlyList<CommandDto>)v);

    public Task<ApiResult<CommandDto>> SubmitCommandAsync(SubmitCommandRequest request, CancellationToken ct) =>
        Send<CommandDto>(HttpMethod.Post, "api/v1/operations/commands", ct, request);

    public Task<ApiResult<CommandDto>> ApproveCommandAsync(Guid id, string? comment, CancellationToken ct) =>
        Send<CommandDto>(HttpMethod.Post, $"api/v1/operations/commands/{id}/approve", ct, new ApproveRequest(comment));

    public Task<ApiResult<CommandDto>> CancelCommandAsync(Guid id, string? reason, CancellationToken ct) =>
        Send<CommandDto>(HttpMethod.Post, $"api/v1/operations/commands/{id}/cancel", ct, new CancelRequest(reason));

    public Task<ApiResult<OperationsAnalyticsReport>> GetAnalyticsAsync(int days, CancellationToken ct) =>
        Get<OperationsAnalyticsReport>("api/v1/operations/analytics" + Qs(("days", days.ToString())), ct);
}
