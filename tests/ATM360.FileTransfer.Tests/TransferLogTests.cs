using Atm360.FileTransfer;
using Xunit;

namespace Atm360.FileTransfer.Tests;

public class TransferLogTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static TransferRecord R(Guid id, string terminal = "ATM1") => new(id, id, 1, terminal, TransferDirection.AtmToServer, "Logs", "a.log", 1000, 512, 0, "abc", TransferState.Pending, 0, T0, T0, null, null);

    [Fact]
    public async Task A_transfer_runs_from_begin_through_progress_to_completed()
    {
        var log = new InMemoryTransferLog();
        var id = Guid.NewGuid();
        await log.BeginAsync(R(id), default);
        await log.ProgressAsync(id, 512, T0.AddSeconds(1), default);
        await log.FinishAsync(id, TransferState.Completed, "abc", null, T0.AddSeconds(2), default);
        var row = (await log.ListAsync(null, 10, default)).Single();
        Assert.Equal(TransferState.Completed, row.State);
        Assert.Equal(1000, row.ConfirmedOffset);
        Assert.Equal(1, row.Attempts);
        Assert.NotNull(row.CompletedUtc);
    }

    [Fact]
    public async Task A_resume_counts_an_attempt_keeps_the_start_time_and_never_moves_the_offset_back()
    {
        var log = new InMemoryTransferLog();
        var id = Guid.NewGuid();
        await log.BeginAsync(R(id), default);
        await log.ProgressAsync(id, 512, T0.AddSeconds(1), default);
        await log.BeginAsync(R(id) with { UpdatedUtc = T0.AddMinutes(5) }, default);
        var row = (await log.ListAsync(null, 10, default)).Single();
        Assert.Equal(2, row.Attempts);
        Assert.Equal(T0, row.StartedUtc);
        Assert.Equal(512, row.ConfirmedOffset);
        await log.ProgressAsync(id, 100, T0.AddMinutes(6), default);   // an older ack cannot move it back
        Assert.Equal(512, (await log.ListAsync(null, 10, default)).Single().ConfirmedOffset);
    }

    [Fact]
    public async Task A_finished_transfer_is_not_changed_by_late_events()
    {
        var log = new InMemoryTransferLog();
        var id = Guid.NewGuid();
        await log.BeginAsync(R(id), default);
        await log.FinishAsync(id, TransferState.Completed, "abc", null, T0, default);
        await log.FinishAsync(id, TransferState.Failed, null, "late", T0.AddMinutes(1), default);
        await log.BeginAsync(R(id), default);
        var row = (await log.ListAsync(null, 10, default)).Single();
        Assert.Equal(TransferState.Completed, row.State);
        Assert.Null(row.Error);
    }

    [Fact]
    public async Task Failure_text_is_cut_to_the_column_size_and_the_list_can_be_filtered_by_terminal()
    {
        var log = new InMemoryTransferLog();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await log.BeginAsync(R(a, "ATM1"), default);
        await log.BeginAsync(R(b, "ATM2"), default);
        await log.FinishAsync(a, TransferState.Failed, null, new string('x', 900), T0, default);
        Assert.Equal(500, (await log.ListAsync("ATM1", 10, default)).Single().Error!.Length);
        Assert.Single(await log.ListAsync("ATM2", 10, default));
    }
}
