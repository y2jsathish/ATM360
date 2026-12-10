using System.Net;
using Atm360.Agent.Transport;
using Atm360.Api.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Tests;

/// <summary>The agent's real sender reports cash levels over three simulated days through the real API into the database, and an operator reads the forecast.</summary>
public class CashForecastEndToEndTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private sealed class Source : ICashLevelSource
    {
        public CashLevelReport? Next { get; set; }

        public int Delivered { get; private set; }

        public CashLevelReport? NextReport(DateTimeOffset now) => Next;

        public void Delivered_(CashLevelReport r) => Delivered++;

        void ICashLevelSource.Delivered(CashLevelReport report) => Delivered_(report);
    }

    [SqlFact]
    public async Task Reported_cash_levels_become_a_forecast_that_survives_a_replenishment()
    {
        var region = Db.Unique("E");
        var atm = Db.SeedAtm(region);
        Db.Exec("DELETE core.CashLevelHistory WHERE AtmId = @a", ("@a", atm.AtmId));
        Db.Exec("UPDATE core.CashCassette SET NoteCount = 2000, ObservedUtc = DATEADD(DAY, -10, SYSUTCDATETIME()) WHERE CassetteId = @c", ("@c", atm.CassetteId));
        var src = new Source();
        var sender = new CashLevelSender(() => new HttpIngestClient(f.AgentClient(atm.TerminalId)), src, Options.Create(new TransportOptions { TerminalId = atm.TerminalId }), TimeProvider.System, NullLogger<CashLevelSender>.Instance);
        var start = DateTimeOffset.UtcNow.AddHours(-72);

        // 48 hours at 12 notes an hour from 2000, a refill to 2000, then 24 hours at 12 an hour again
        int Level(int h) => h < 48 ? 2000 - (12 * h) : 2000 - (12 * (h - 48));
        for (var h = 0; h <= 72; h++)
        {
            src.Next = new CashLevelReport(start.AddHours(h), [new CashUnitReportDto(2, "CashDispenser", 1, 1, "AED", 100, Level(h), 2000, 100, 2000, 1)]);
            await sender.SendOnceAsync(default);
        }

        Assert.Equal(73, src.Delivered);
        Assert.Equal(Level(72), Db.Scalar<int>("SELECT NoteCount FROM core.CashCassette WHERE CassetteId = @c", ("@c", atm.CassetteId)));
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM core.CashLevelHistory WHERE CassetteId = @c AND Replenished = 1", ("@c", atm.CassetteId)));   // the refill at hour 48
        Assert.InRange(Db.Scalar<int>("SELECT COUNT(*) FROM core.CashLevelHistory WHERE CassetteId = @c", ("@c", atm.CassetteId)), 70, 74);

        var op = f.ClientFor("olivia", ["Operator"], [region]);
        var cass = Assert.Single((await (await op.GetAsync($"/api/v1/atms/{atm.TerminalId}/forecast")).ReadAsync<AtmForecastDto>()).Cassettes);
        Assert.Equal("Forecast", cass.Status);
        Assert.InRange(cass.NotesPerHour!.Value, 11.5, 12.5);                      // the refill is not a negative withdrawal
        var expectedLow = DateTimeOffset.UtcNow.AddHours((Level(72) - 100) / 12.0);
        Assert.InRange((cass.LowAt!.Value - expectedLow).TotalHours, -4, 4);

        var outlook = await (await op.GetAsync("/api/v1/analytics/cash-outlook?hours=168")).ReadAsync<CashOutlookDto>();
        Assert.Equal(atm.TerminalId, Assert.Single(outlook.Items).TerminalId);
        Assert.Equal(HttpStatusCode.OK, (await op.GetAsync("/api/v1/analytics/capacity")).StatusCode);
    }
}
