using Atm360.Api.Contracts;
using Atm360.Web.Services.Api;
using Atm360.Web.Services.Live;

namespace Atm360.Web.Tests.Support;

public sealed class FakeTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class FakeApi : IAtm360Api
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 18, 8, 0, 0, TimeSpan.Zero);

    public ApiFailure FailAll { get; set; }

    public FleetSummaryDto Summary { get; set; } = new(
        3,
        [new("InService", 2), new("OutOfService", 1)],
        [new("Connected", 1), new("Silent", 1), new("Disconnected", 1)],
        [new("Healthy", 1), new("Degraded", 1), new("Critical", 1)],
        [new("North", 2), new("South", 1)],
        [new("DieboldNixdorf", 2), new("NCR", 1)],
        4, 1, 0, T0);

    public List<AtmSummaryDto> Atms { get; set; } =
    [
        Atm("DN200V-LAB01", "DieboldNixdorf", "Connected", "Healthy", 95),
        Atm("NCR-0002", "NCR", "Silent", "Degraded", 60),
        Atm("DN-0003", "DieboldNixdorf", "Disconnected", "Critical", 20),
    ];

    public AtmDetailDto? Detail { get; set; }

    public List<CashAcceptorUnitView> CimUnits { get; set; } = [];

    public int Calls { get; private set; }

    public AtmQuery? LastAtmQuery { get; private set; }

    public DeviceQuery? LastDeviceQuery { get; private set; }

    public FleetEventQuery? LastEventQuery { get; private set; }

    public List<DeviceRowDto> Devices { get; set; } =
    [
        Dev("IDC", "CardReader", "Online", "Clear"), Dev("CDM", "CashDispenser", "Online", "Raised", 12), Dev("CIM", "CashAcceptor", "Online", "Clear"),
        Dev("PTR", "ReceiptPrinter", "Online", "Clear"), Dev("SIU", "SIU", "Online", "Clear"),
    ];

    public List<EventDto> FleetEvents { get; set; } = [];

    public ApiFailure QuarantineFailure { get; set; }

    public List<QuarantineItemDto> Quarantine { get; set; } = [];

    public static DeviceRowDto Dev(string suffix, string cls, string state, string alarm, int? raw = null) =>
        new("DN200V-LAB01", "DieboldNixdorf", "North", "Branch", "City", "DN200V-" + suffix, cls, state, alarm, null, raw, T0.AddMinutes(-1), T0.AddMinutes(-1), alarm == "Raised" ? 1 : 0, alarm == "Raised" ? "Major" : null);

    public static AtmSummaryDto Atm(string id, string vendor, string conn, string health, int score) =>
        new(id, vendor, "DN200V", "Branch " + id, "City", "North", "Standard", conn, conn == "Connected" ? "InService" : "OutOfService", T0.AddHours(-1), false, score, health, T0.AddMinutes(-2), 0);

    public static DeviceDto Device(string name, string cls, string state = "Online", string alarm = "Clear") =>
        new(name, cls, "DN", "M", "S1", "1.0", new DeviceStatusDto(state, alarm, null, null, null, null, null, null, T0.AddMinutes(-1)), []);

    private ApiResult<T> R<T>(T v)
    {
        Calls++;
        return FailAll == ApiFailure.None ? ApiResult<T>.Success(v, T0) : ApiResult<T>.Fail(FailAll, null, T0);
    }

    public Task<ApiResult<FleetSummaryDto>> GetFleetSummaryAsync(CancellationToken ct) => Task.FromResult(R(Summary));

    public Task<ApiResult<PagedResult<AtmSummaryDto>>> ListAtmsAsync(AtmQuery q, CancellationToken ct)
    {
        LastAtmQuery = q;
        var items = Atms.Where(a => q.Connectivity is null || a.Connectivity == q.Connectivity).ToList();
        return Task.FromResult(R(new PagedResult<AtmSummaryDto>(items, items.Count, q.Page, q.PageSize)));
    }

    public Task<ApiResult<PagedResult<DeviceRowDto>>> ListDevicesAsync(DeviceQuery q, CancellationToken ct)
    {
        LastDeviceQuery = q;
        var items = Devices.Where(d => (q.DeviceClass is null || d.DeviceClass == q.DeviceClass) && (q.State is null || d.State == q.State) && (q.Alarm is null || d.Alarm == q.Alarm)).ToList();
        return Task.FromResult(R(new PagedResult<DeviceRowDto>(items, items.Count, q.Page, q.PageSize)));
    }

    public Task<ApiResult<CursorPage<EventDto>>> ListFleetEventsAsync(FleetEventQuery q, CancellationToken ct)
    {
        LastEventQuery = q;
        return Task.FromResult(R(new CursorPage<EventDto>(FleetEvents, null)));
    }

    public Task<ApiResult<QuarantinePageDto>> ListQuarantineAsync(QuarantineQuery q, CancellationToken ct) =>
        Task.FromResult(QuarantineFailure != ApiFailure.None
            ? ApiResult<QuarantinePageDto>.Fail(QuarantineFailure, "The API database login cannot read evt.QuarantinedEvents.", T0)
            : R(new QuarantinePageDto(Quarantine, Quarantine.Count, q.Page, q.PageSize, [.. Quarantine.GroupBy(x => x.ReasonCode).Select(g => new FleetCount(g.Key, g.Count()))])));

    public Task<ApiResult<AtmDetailDto>> GetAtmAsync(string terminalId, CancellationToken ct) =>
        Task.FromResult(Detail is null ? ApiResult<AtmDetailDto>.Fail(ApiFailure.NotFound, null, T0) : R(Detail));

    public Task<ApiResult<CursorPage<EventDto>>> GetEventsAsync(string t, DateTimeOffset? f, DateTimeOffset? to, string? s, string? ty, int? l, string? c, CancellationToken ct) =>
        Task.FromResult(R(new CursorPage<EventDto>([], null)));

    public Task<ApiResult<IReadOnlyList<HealthPointDto>>> GetHealthHistoryAsync(string t, DateTimeOffset? f, DateTimeOffset? to, CancellationToken ct) => Task.FromResult(R<IReadOnlyList<HealthPointDto>>([]));

    public Task<ApiResult<IReadOnlyList<StatusChangeDto>>> GetStatusHistoryAsync(string t, DateTimeOffset? f, DateTimeOffset? to, CancellationToken ct) => Task.FromResult(R<IReadOnlyList<StatusChangeDto>>([]));

    public Task<ApiResult<IReadOnlyList<CashPointDto>>> GetCashHistoryAsync(string t, DateTimeOffset? f, DateTimeOffset? to, CancellationToken ct) => Task.FromResult(R<IReadOnlyList<CashPointDto>>([]));

    public Task<ApiResult<IReadOnlyList<CashAcceptorUnitView>>> GetCashAcceptorUnitsAsync(string t, CancellationToken ct) => Task.FromResult(R<IReadOnlyList<CashAcceptorUnitView>>(CimUnits));

    public Task<ApiResult<IReadOnlyList<CashAttentionDto>>> GetCashAttentionAsync(CancellationToken ct) => Task.FromResult(R<IReadOnlyList<CashAttentionDto>>([]));

    public List<AlertDto> Alerts { get; set; } = [];

    public List<AlertCommentDto> Comments { get; set; } = [];

    public string? CommentsFailureDetail { get; set; }

    public List<(Guid Id, string? Assignee, string? ETag)> AssignCalls { get; } = [];

    public List<(string Body, string? Kind)> CommentCalls { get; } = [];

    public Task<ApiResult<PagedResult<AlertDto>>> ListAlertsAsync(AlertQuery q, CancellationToken ct) => Task.FromResult(R(new PagedResult<AlertDto>(Alerts, Alerts.Count, 1, 50)));

    public Task<ApiResult<AlertDetailDto>> GetAlertAsync(Guid id, CancellationToken ct)
    {
        var a = Alerts.FirstOrDefault(x => x.AlertId == id);
        return Task.FromResult(a is null ? ApiResult<AlertDetailDto>.Fail(ApiFailure.NotFound, null, T0) : R(new AlertDetailDto(a, [])));
    }

    public Task<ApiResult<AlertDto>> AssignAlertAsync(Guid id, string? assignee, string? etag, CancellationToken ct)
    {
        AssignCalls.Add((id, assignee, etag));
        var i = Alerts.FindIndex(x => x.AlertId == id);
        if (i < 0) { return Task.FromResult(ApiResult<AlertDto>.Fail(ApiFailure.NotFound, null, T0)); }
        Alerts[i] = Alerts[i] with { AssignedTo = assignee == "@me" ? "olivia" : assignee, ETag = "etag-after-assign" };
        return Task.FromResult(R(Alerts[i]));
    }

    public Task<ApiResult<IReadOnlyList<AlertCommentDto>>> ListAlertCommentsAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(CommentsFailureDetail is not null ? ApiResult<IReadOnlyList<AlertCommentDto>>.Fail(ApiFailure.Unavailable, CommentsFailureDetail, T0) : R<IReadOnlyList<AlertCommentDto>>(Comments));

    public Task<ApiResult<AlertCommentDto>> AddAlertCommentAsync(Guid id, string body, string? kind, CancellationToken ct)
    {
        CommentCalls.Add((body, kind));
        var c = new AlertCommentDto(Comments.Count + 1, T0, "olivia", kind ?? "Comment", body);
        Comments.Add(c);
        return Task.FromResult(R(c));
    }

    public Task<ApiResult<AlertDto>> ChangeAlertAsync(Guid id, string action, string? etag, string? note, CancellationToken ct) => Task.FromResult(ApiResult<AlertDto>.Fail(ApiFailure.NotFound, null, T0));

    public Task<ApiResult<ReliabilityDto>> GetReliabilityAsync(int days, string groupBy, string? region, CancellationToken ct, DateTimeOffset? from = null, DateTimeOffset? to = null, string? vendor = null)
    {
        LastReliability = (days, from, to, vendor);
        return Task.FromResult(Reliability is null ? ApiResult<ReliabilityDto>.Fail(ApiFailure.NotFound, null, T0) : R(Reliability));
    }

    public (int Days, DateTimeOffset? From, DateTimeOffset? To, string? Vendor)? LastReliability { get; private set; }

    public ReliabilityDto? Reliability { get; set; }

    public FleetTrendDto? Trend { get; set; }

    public FaultTrendDto? Fault { get; set; }

    public Task<ApiResult<FleetTrendDto>> GetFleetTrendsAsync(DateTimeOffset? from, DateTimeOffset? to, string bucket, string? region, string? vendor, CancellationToken ct) =>
        Task.FromResult(Trend is null ? ApiResult<FleetTrendDto>.Fail(ApiFailure.NotFound, null, T0) : R(Trend));

    public Task<ApiResult<FaultTrendDto>> GetFaultTrendAsync(DateTimeOffset? from, DateTimeOffset? to, string bucket, string? region, string? vendor, CancellationToken ct) =>
        Task.FromResult(Fault is null ? ApiResult<FaultTrendDto>.Fail(ApiFailure.NotFound, null, T0) : R(Fault));

    public Task<ApiResult<RecurringFaultsDto>> GetRecurringFaultsAsync(int days, int min, string? region, int limit, CancellationToken ct) => Task.FromResult(R(new RecurringFaultsDto(T0, days, min, false, [])));

    public Task<ApiResult<AtmForecastDto>> GetForecastAsync(string t, CancellationToken ct) => Task.FromResult(ApiResult<AtmForecastDto>.Fail(ApiFailure.NotFound, null, T0));

    public Task<ApiResult<CashOutlookDto>> GetCashOutlookAsync(int hours, string? region, int limit, CancellationToken ct) => Task.FromResult(R(new CashOutlookDto(T0, hours, 0, 0, false, [])));

    public Task<ApiResult<PresenceDto>> GetPresenceAsync(CancellationToken ct) => Task.FromResult(ApiResult<PresenceDto>.Fail(ApiFailure.Forbidden, null, T0));

    public Task<ApiResult<string>> GetReadinessAsync(CancellationToken ct) => Task.FromResult(R("Healthy"));

    public List<CommandTypeDto> Catalogue { get; set; } =
    [
        new("health.snapshot", "ATM health snapshot", "Level1", 0, true, ["format"], "Low"),
        new("logs.collect", "Collect logs", "Level1", 0, false, ["source", "sinceMinutes"], "Medium"),
        new("services.restart", "Restart a managed service", "Level2", 1, true, ["service"], "High"),
    ];

    public List<CommandDto> Commands { get; set; } = [];

    public SubmitCommandRequest? LastSubmit { get; private set; }

    public (Guid Id, string? Comment)? LastApprove { get; private set; }

    public List<TransferDto> Transfers { get; set; } = [];

    public ApiFailure TransferFailure { get; set; }

    public Task<ApiResult<IReadOnlyList<TransferDto>>> GetTransfersAsync(string? terminalId, CancellationToken ct) =>
        Task.FromResult(TransferFailure != ApiFailure.None ? ApiResult<IReadOnlyList<TransferDto>>.Fail(TransferFailure, null, T0) : R<IReadOnlyList<TransferDto>>([.. Transfers.Where(t => terminalId is null || t.TerminalId == terminalId)]));

    public List<LibraryFileDto> Library { get; set; } = [];

    public (string Name, long Length)? LastUpload { get; private set; }

    public ApiFailure UploadFailure { get; set; }

    public byte[]? ReceivedBytes { get; set; }

    public Task<ApiResult<IReadOnlyList<LibraryFileDto>>> GetTransferLibraryAsync(CancellationToken ct) => Task.FromResult(R<IReadOnlyList<LibraryFileDto>>([.. Library]));

    public async Task<ApiResult<LibraryFileDto>> UploadLibraryFileAsync(string name, Stream content, long length, CancellationToken ct)
    {
        if (UploadFailure != ApiFailure.None) { return ApiResult<LibraryFileDto>.Fail(UploadFailure, "A library file with that name already exists.", T0); }
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        LastUpload = (name, ms.Length);
        var f = new LibraryFileDto(name, ms.Length, new string('a', 64), T0);
        Library.Add(f);
        return R(f);
    }

    public Task<ApiResult<ReceivedFile>> DownloadTransferAsync(Guid transferId, CancellationToken ct) =>
        Task.FromResult(ReceivedBytes is null ? ApiResult<ReceivedFile>.Fail(ApiFailure.NotFound, null, T0) : R(new ReceivedFile("report.txt", new MemoryStream(ReceivedBytes), new string('b', 64), new MemoryStream())));

    public EjDownloadRequest? LastEjDownload { get; private set; }

    public ApiFailure EjDownloadFailure { get; set; }

    public Task<ApiResult<ReceivedFile>> DownloadEjAsync(EjDownloadRequest request, CancellationToken ct)
    {
        LastEjDownload = request;
        return Task.FromResult(EjDownloadFailure != ApiFailure.None
            ? ApiResult<ReceivedFile>.Fail(EjDownloadFailure, "That range is over the 20 MB limit. Ask for a smaller range.", T0)
            : R(new ReceivedFile("ej.txt", new MemoryStream("journal"u8.ToArray()), null, new MemoryStream())));
    }

    public List<EjSourceDto> EjSources { get; set; } = [];

    public ApiFailure EjFailure { get; set; }

    public Task<ApiResult<IReadOnlyList<EjSourceDto>>> GetEjSourcesAsync(string? terminalId, CancellationToken ct) =>
        Task.FromResult(EjFailure != ApiFailure.None ? ApiResult<IReadOnlyList<EjSourceDto>>.Fail(EjFailure, null, T0) : R<IReadOnlyList<EjSourceDto>>([.. EjSources.Where(s => terminalId is null || s.TerminalId == terminalId)]));

    public Task<ApiResult<IReadOnlyList<CommandTypeDto>>> GetCommandCatalogueAsync(CancellationToken ct) => Task.FromResult(R<IReadOnlyList<CommandTypeDto>>(Catalogue));

    public Task<ApiResult<IReadOnlyList<CommandDto>>> ListCommandsAsync(string? terminalId, string? state, int take, CancellationToken ct) =>
        Task.FromResult(R<IReadOnlyList<CommandDto>>([.. Commands.Where(c => (terminalId is null || c.TerminalId == terminalId) && (state is null || c.State == state))]));

    public Task<ApiResult<CommandDto>> SubmitCommandAsync(SubmitCommandRequest request, CancellationToken ct)
    {
        LastSubmit = request;
        var dto = new CommandDto(Guid.NewGuid(), Guid.NewGuid(), request.TerminalId, request.Type, "Level1", "Pending", request.Parameters ?? [], request.Reason, request.ChangeTicket, "alice", T0, T0.AddHours(1), T0, 0, [], false, 0, null, null);
        Commands.Add(dto);
        return Task.FromResult(R(dto));
    }

    public Task<ApiResult<CommandDto>> ApproveCommandAsync(Guid id, string? comment, CancellationToken ct)
    {
        LastApprove = (id, comment);
        return Task.FromResult(R(Commands.First(c => c.Id == id)));
    }

    public Task<ApiResult<CommandDto>> CancelCommandAsync(Guid id, string? reason, CancellationToken ct) => Task.FromResult(R(Commands.First(c => c.Id == id)));
}

public sealed class FakeLive : ILiveFeed
{
    public LiveState State { get; set; } = LiveState.Connected;

    public bool HasFleetFeed { get; set; } = true;

    public DateTimeOffset? LastMessageUtc { get; set; }

    public event Action<LiveState>? StateChanged;

    public event Action<AlertDto>? AlertChanged;

    public event Action<IReadOnlyList<EventDto>>? EventsAccepted;

    public event Action<AtmStatusChangedDto>? AtmStatusChanged;

    public event Action<HeartbeatSeenDto>? HeartbeatSeen;

    public event Action<HealthChangedDto>? HealthChanged;

    public event Action? Resynchronise;

    public List<string> Joined { get; } = [];

    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

    public Task JoinAtmAsync(string terminalId, CancellationToken ct) { Joined.Add(terminalId); return Task.CompletedTask; }

    public Task LeaveAtmAsync(string terminalId, CancellationToken ct) { Joined.Remove(terminalId); return Task.CompletedTask; }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public void RaiseStatus(AtmStatusChangedDto c) => AtmStatusChanged?.Invoke(c);

    public void RaiseAlert(AlertDto a) => AlertChanged?.Invoke(a);

    public void RaiseEvents(IReadOnlyList<EventDto> e) => EventsAccepted?.Invoke(e);

    public void RaiseHeartbeat(HeartbeatSeenDto h) => HeartbeatSeen?.Invoke(h);

    public void RaiseHealth(HealthChangedDto h) => HealthChanged?.Invoke(h);

    public void RaiseResync() => Resynchronise?.Invoke();

    public void SetState(LiveState s) { State = s; StateChanged?.Invoke(s); }
}
