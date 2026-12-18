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

public class TransferSweepTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static TransferRecord R(Guid id, DateTimeOffset at) => new(id, id, 1, "ATM1", TransferDirection.AtmToServer, "Logs", "a.log", 1000, 512, 0, "abc", TransferState.Pending, 0, at, at, null, null);

    [Fact]
    public async Task Only_idle_running_transfers_are_failed_and_finished_ones_are_left_alone()
    {
        var log = new InMemoryTransferLog();
        var idle = Guid.NewGuid();
        var fresh = Guid.NewGuid();
        var done = Guid.NewGuid();
        await log.BeginAsync(R(idle, T0), default);
        await log.BeginAsync(R(fresh, T0.AddHours(2)), default);
        await log.BeginAsync(R(done, T0), default);
        await log.FinishAsync(done, TransferState.Completed, "abc", null, T0, default);
        var n = await log.SweepAbandonedAsync(T0.AddHours(1), T0.AddHours(3), default);
        Assert.Equal(1, n);
        var rows = (await log.ListAsync(null, 10, default)).ToDictionary(r => r.TransferId);
        Assert.Equal(TransferState.Failed, rows[idle].State);
        Assert.Contains("Abandoned", rows[idle].Error);
        Assert.Equal(TransferState.Running, rows[fresh].State);
        Assert.Equal(TransferState.Completed, rows[done].State);
        Assert.Equal(0, await log.SweepAbandonedAsync(T0.AddHours(1), T0.AddHours(3), default));   // a second sweep finds nothing
    }
}

public class PushLibraryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pl-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static MemoryStream S(string t) => new(System.Text.Encoding.UTF8.GetBytes(t));

    [Fact]
    public async Task A_file_is_added_listed_with_its_hash_and_never_overwritten()
    {
        var lib = new PushLibrary(_dir, 1024);
        var a = await lib.AddAsync("patch.dat", S("hello"), default);
        Assert.Equal(LibraryOutcome.Added, a.Outcome);
        Assert.Equal(Hex.Sha256("hello"u8), a.File!.Sha256);
        Assert.Equal(LibraryOutcome.Exists, (await lib.AddAsync("patch.dat", S("other"), default)).Outcome);
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(_dir, "patch.dat")));
        var list = await lib.ListAsync(default);
        Assert.Single(list);
        Assert.Equal(a.File.Sha256, list[0].Sha256);
    }

    [Theory]
    [InlineData("run.exe")]
    [InlineData("a.ps1")]
    [InlineData("../x.txt")]
    [InlineData("sub/x.txt")]
    [InlineData("a\\b.txt")]
    [InlineData("100%.txt")]
    [InlineData("C:x.txt")]
    [InlineData("")]
    [InlineData("x.txt.upload")]
    public async Task Executable_and_path_like_names_are_refused(string name)
    {
        var r = await new PushLibrary(_dir, 1024).AddAsync(name, S("x"), default);
        Assert.Equal(LibraryOutcome.BadName, r.Outcome);
    }

    [Fact]
    public async Task An_oversize_or_empty_upload_leaves_nothing_behind()
    {
        var lib = new PushLibrary(_dir, 10);
        Assert.Equal(LibraryOutcome.TooLarge, (await lib.AddAsync("big.dat", S(new string('x', 50)), default)).Outcome);
        Assert.Equal(LibraryOutcome.Empty, (await lib.AddAsync("none.dat", S(""), default)).Outcome);
        Assert.Empty(Directory.GetFiles(_dir));
        Assert.Empty(await lib.ListAsync(default));
    }
}
